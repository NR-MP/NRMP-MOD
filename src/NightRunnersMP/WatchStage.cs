#if GAME_ONLINE
using System;
using System.Collections.Generic;
using BepInEx.Logging;
using Cysharp.Threading.Tasks;
using LiteNetLib.Utils;
using NightRunnersMP.Shared;
using PlanetJem.Core;
using PlanetJem.Environment;
using PlanetJem.GameCamera;
using PlanetJem.Multiplayer;
using PlanetJem.Net;
using PlanetJem.Races;
using PlanetJem.Rendering;
using UnityEngine;

namespace NightRunnersMP;

// a racer's game says which part of the race it's in, a watcher's plays the same part from its own copy of the race prefab
internal sealed class WatchStage
{
    private const float LateSeconds = 8f;
    // under LateSeconds, an intro held longer than that wouldn't play at all
    private const float HoldSeconds = 7f;
    private const float JumpMetres = 60f;
    private const float AwayMetres = 300f;
    private const float StaleSeconds = 60f;
    private const float StarterSeconds = 2f;
    private const float CrowdSeconds = 15f;

    private struct News
    {
        public RaceNews Said;
        public float At;
    }

    private readonly ManualLogSource _log;
    private readonly Action<NetDataWriter> _send;
    private readonly Func<System.Numerics.Vector3, Vector3> _toLocal;
    private readonly Spectate _spectate;
    private readonly EndingCar _beside;
    private readonly WatchResults _results;
    private readonly Dictionary<byte, News> _news = new();
    private readonly NetDataWriter _writer = new();

    private RaceHost _host;
    private RaceHost _ended;
    private RaceNews _told;
    private double _toldGo;
    private float _nextLook;

    private GameObject _holder;
    private raceSpot_startObject _spot;
    private AudioSource _audio;
    private RaceCrowd _crowd;
    private cinematic_Generic _playing;
    private bool _startCrowd;
    private int _route = -1;
    private int _failed = -1;
    private RaceNews _shown;
    private float _shownAt;
    private bool _sounded;
    private bool _flagged;
    private bool _launched;
    private UniTask _road;
    private bool _roadAsked;
    private bool _roadIn;
    private bool _roadHeld;
    private Vector3 _roadAt;
    private Vector3 _seenAt;
    private float _heldFrom;
    private bool _linedUp;
    private PostProcessDepthOfField _lens;
    private byte _rival = Protocol.NoSlot;
    private string _rivalName = "";
    private bool _resulted;
    private bool _decided;
    private PostProcessDepthOfField? _focus;

    public WatchStage(ManualLogSource log, Action<NetDataWriter> send, Func<System.Numerics.Vector3, Vector3> toLocal, Spectate spectate, EndingCar beside)
    {
        _log = log;
        _send = send;
        _toLocal = toLocal;
        _spectate = spectate;
        _beside = beside;
        _results = new WatchResults(log);
    }

    public bool Playing => _playing != null;

    public bool Results => _results.Open;

    // my own race's, not one i'm watching
    public bool InCutscene { get; private set; }

    // the racer is somewhere in the race my copy can show
    public bool Knows(Remote remote) => remote != null && _news.TryGetValue(remote.Id, out var news) && news.Said.Stage != WatchedStage.None
        && (news.Said.Stage == WatchedStage.Racing || Time.unscaledTime - news.At < StaleSeconds);

    public bool Ending(Remote remote) => remote != null && (_results.Open || _holder != null && !_decided && _news.TryGetValue(remote.Id, out var news) && news.Said.Stage == WatchedStage.Finish
        && Time.unscaledTime - news.At < StaleSeconds);

    public void Receive(NetDataReader reader)
    {
        var slot = reader.GetByte();
        var said = RaceNews.Read(reader);
        // a watcher has the results instead of the ending
        if (said.Stage == WatchedStage.Outro)
            said.Stage = WatchedStage.Finish;
        _news[slot] = new News { Said = said, At = Time.unscaledTime };
    }

    public void Forget(byte slot) => _news.Remove(slot);

    public void Clear()
    {
        _news.Clear();
        _told = default;
        _failed = -1;
        _spectate.Holding = false;
        _results.Close();
        _ended = null;
        _beside.Release();
        Drop();
    }

    public void Tick(bool online)
    {
        try
        {
            if (online)
                Tell();
            EndRace();
            _beside.Rival = NetSystem.CurrentPlayerRace?.Other.Value ?? (_route != -1 ? _rival : Protocol.NoSlot);
        }
        catch (Exception e)
        {
            _log.LogWarning($"Race stage not told: {e.Message}");
        }
        try
        {
            Show();
        }
        catch (Exception e)
        {
            _log.LogError($"Showing the race's staging failed: {e}");
            _failed = _route;
            _spectate.Holding = false;
            Part(_results.Close);
            Drop();
        }
    }

    private void Tell()
    {
        InCutscene = false;
        var race = NetSystem.CurrentPlayerRace;
        // the server settles the race while its ending still plays
        if (race == null && (_host == null || _host.Phase is not (RacePhase.Outro or RacePhase.Results)))
        {
            _host = null;
            if (_told.Stage != WatchedStage.None)
                Say(default);
            return;
        }
        if (_host == null)
        {
            if (Time.unscaledTime < _nextLook)
                return;
            _nextLook = Time.unscaledTime + 0.5f;
            _host = UnityEngine.Object.FindObjectOfType<RaceHost>();
            if (_host == null)
                return;
        }
        var stage = StageOf(_host);
        InCutscene = stage is WatchedStage.Intro or WatchedStage.Burnout or WatchedStage.Finish or WatchedStage.Outro;
        var extra = 0;
        if (_host.Phase == RacePhase.Results)
        {
            stage = _told.Stage == WatchedStage.Outro ? WatchedStage.Outro : WatchedStage.Finish;
            extra = Score(_host.roundWins_, _host.roundLosses_);
        }
        else if (stage is WatchedStage.Finish or WatchedStage.Outro)
        {
            if (_told.Stage is WatchedStage.Finish or WatchedStage.Outro && _told.Round == _host.pvpRound_)
                extra = _told.Extra;
            // decided before the photo, but the game counts the round after it. a battle is decided later
            else if (stage == WatchedStage.Finish && !_host.IsBattle)
                extra = Score(_host.roundWins_ + (_host.lastRoundWon_ ? 1 : 0), _host.roundLosses_ + (_host.lastRoundWon_ ? 0 : 1));
        }
        if (stage == WatchedStage.None)
            return;
        var again = stage == WatchedStage.Countdown ? Math.Abs(_host.pvpGoAt_ - _toldGo) > 0.05 : extra != 0 && extra != _told.Extra;
        if (stage == _told.Stage && _host.pvpRound_ == _told.Round && !again)
            return;
        var news = new RaceNews { Stage = stage, Round = (byte)_host.pvpRound_, Route = race != null ? (int)race.Race : _told.Route, Extra = (ushort)extra };
        if ((extra & RaceNews.ResultsFlag) != 0)
        {
            news.Second = _host.lastRoundWon_;
            news.SoundIn = Hundredths(_host.playerCar_) | (_host.opponentCar_ is { racer_isFinished: true } other ? Hundredths(other) << 16 : 0);
        }
        if (stage == WatchedStage.Countdown && race != null)
        {
            _toldGo = _host.pvpGoAt_;
            // the game starts the sound a second after the time both agreed on
            news.SoundIn = (int)((_host.pvpCountdownAt_ + 1.0 - race.Now) * 1000);
            news.Extra = (ushort)Math.Clamp(_host.pvpCountdownExtraMs_, 0, ushort.MaxValue);
            var second = _host.startObject_?.race_coutdownSound_2;
            news.Second = second != null && _host.cinematicAudio_ != null && _host.cinematicAudio_.clip == second;
        }
        Say(news);
    }

    private int Score(int wins, int losses) =>
        RaceNews.ResultsFlag | Math.Min(wins, 15) | Math.Min(losses, 15) << 4 | Math.Min(RaceInviteRules.WinsNeeded(_host.roundTotal_), 15) << 8;

    private static int Hundredths(RCC_CarControllerV3 car) =>
        car != null ? (int)Math.Clamp(car.cached_time.TotalMilliseconds / 10, 0, ushort.MaxValue) : 0;

    private void EndRace()
    {
        if (_ended is null)
        {
            if (_host == null || _host.Phase != RacePhase.Outro || NetSystem.CurrentPlayerRace is not { } race)
                return;
            _ended = _host;
            _beside.Hold(race.Other.Value, _host.startObject_);
        }
        if (_ended != null && _ended.Phase is RacePhase.Outro or RacePhase.Results)
            return;
        _ended = null;
        _beside.Release();
    }

    private static WatchedStage StageOf(RaceHost host)
    {
        var spot = host.startObject_;
        if (spot == null)
            return WatchedStage.None;
        if (Runs(spot.outroCinematic_1))
            return WatchedStage.Outro;
        if (Runs(spot.finishCinematic))
            return WatchedStage.Finish;
        if (Runs(spot.introCinematic))
            return WatchedStage.Intro;
        if (Runs(spot.burnoutCinematic))
            return WatchedStage.Burnout;
        return host.Phase switch
        {
            RacePhase.Countdown when !host.pvpLaunched_ && host.pvpGoAt_ < double.MaxValue => WatchedStage.Countdown,
            RacePhase.Racing => WatchedStage.Racing,
            _ => WatchedStage.None,
        };
    }

    private static bool Runs(cinematic_Generic cinematic) => cinematic != null && cinematic.cinematicInProgress && cinematic.isActiveAndEnabled;

    private void Say(RaceNews news)
    {
        _told = news;
        _writer.Reset();
        _writer.Put((byte)MsgType.RaceStage);
        news.Write(_writer);
        _send(_writer);
    }

    private void Show()
    {
        var target = _spectate.Riding && !_spectate.Passenger ? _spectate.Target : null;
        if (_results.Open && (target == null || _results.Done))
        {
            _results.Close();
            Wipe(GodConstant.Instance, 0.3f);
            if (target != null && _decided && !_spectate.Held)
            {
                _spectate.Stop("The race is over");
                target = null;
            }
        }
        if (target == null || !Knows(target))
        {
            Release("nothing to show");
            Drop();
            return;
        }
        var news = _news[target.Id];
        // the race is off the server's list before its ending plays
        if (_spectate.Rival() is { } rival)
        {
            _rival = rival.Id;
            _rivalName = rival.Name;
        }
        if (news.Said.Route != _route)
        {
            Drop();
            _route = news.Said.Route;
            if (_route != _failed && !Build())
                _failed = _route;
        }
        if (_holder == null)
        {
            Release("no cutscenes");
            return;
        }
        var at = _toLocal(System.Numerics.Vector3.Zero);
        if ((_holder.transform.position - at).sqrMagnitude > 0.0001f)
            _holder.transform.position = at;
        Road(news.Said.Stage, at);
        if (news.Said.Stage != _shown.Stage || news.Said.Round != _shown.Round || news.Said.Stage == WatchedStage.Countdown && news.At != _shownAt)
        {
            if (Hold(news))
                return;
            Enter(news);
        }
        Run(news);
    }

    // the racers' own games wait for the road before their intro
    private bool Hold(News news)
    {
        if (news.Said.Stage != WatchedStage.Intro || Time.unscaledTime - news.At > HoldSeconds)
        {
            Release(news.Said.Stage == WatchedStage.Intro ? "took too long" : $"already at {news.Said.Stage}");
            return false;
        }
        if (!_spectate.Holding)
        {
            EndCinematic();
            _spectate.Holding = true;
            _heldFrom = Time.unscaledTime;
        }
        var cars = _spectate.CarsReady;
        if (cars && !_roadAsked)
            AskRoad(_seenAt);
        if (_roadAsked && !_roadIn)
            _roadIn = !_roadHeld || _road.Status == UniTaskStatus.Succeeded;
        if (!cars || !_roadIn)
            return true;
        Release("all there");
        return false;
    }

    // between rounds the cars go back to the start while the driving camera, and the map loading with it, is off
    private void Road(WatchedStage stage, Vector3 origin)
    {
        var body = _spectate.Target.Body;
        if (body == null)
            return;
        var place = body.transform.position - origin;
        var jumped = (place - _seenAt).sqrMagnitude > JumpMetres * JumpMetres;
        _seenAt = place;
        if (stage == WatchedStage.Racing)
        {
            if ((place - _roadAt).sqrMagnitude > AwayMetres * AwayMetres)
                LetRoadGo();
        }
        else if (jumped && _shown.Stage is WatchedStage.Finish or WatchedStage.Intro)
            AskRoad(place);
    }

    private void AskRoad(Vector3 place)
    {
        if (_roadAsked && (place - _roadAt).sqrMagnitude < JumpMetres * JumpMetres)
            return;
        _roadAsked = true;
        _roadAt = place;
        _roadIn = false;
        _roadHeld = MapChunkStreamer.Instance is { IsStreamingActive: true };
        if (_roadHeld)
            _road = MapChunkStreamer.HoldZonesAroundAndWaitAsync(_spectate.Target.Body.transform.position, HoldSeconds, Il2CppSystem.Threading.CancellationToken.None);
        _log.LogInfo($"Watch: asked for the road at the start, map loading {(_roadHeld ? $"on, {_road.Status}" : "off")}");
    }

    private void LetRoadGo()
    {
        if (!_roadAsked)
            return;
        _roadAsked = _roadIn = false;
        if (_roadHeld && MapChunkStreamer.Instance != null)
            MapChunkStreamer.ReleaseHeldZones();
        _roadHeld = false;
    }

    private void Release(string why)
    {
        if (!_spectate.Holding)
            return;
        _spectate.Holding = false;
        _log.LogInfo($"Watch: held the intro {Time.unscaledTime - _heldFrom:0.0} s, {why}, cars {(_spectate.CarsReady ? "there" : "missing")}, road {(_roadIn ? "there" : _roadAsked ? $"not in, {_road.Status}" : "not asked for")}");
    }

    private bool Build()
    {
        if (GameMaster.RaceRegistry is not { } registry || !registry.TryGetPrefab((RaceId)_route, out var prefab) || prefab == null)
        {
            _log.LogWarning($"Watch: no prefab for race {_route}, showing it without the cutscenes");
            return false;
        }
        _holder = new GameObject("NRMP watched race");
        _holder.SetActive(false);
        _holder.transform.position = _toLocal(System.Numerics.Vector3.Zero);
        // under an inactive parent the race never wakes up, so it can go before it starts anything
        var copy = UnityEngine.Object.Instantiate(prefab, _holder.transform);
        var root = copy.transform;
        _spot = copy.startObject_;
        Off(copy.finishFlybyEnd_);
        _audio = copy.cinematicAudio_;
        UnityEngine.Object.DestroyImmediate(copy);
        if (_spot == null || root.GetComponentInChildren<RaceHost>(true) != null)
        {
            _log.LogWarning($"Watch: race {_route} can't be shown without running it, no cutscenes");
            Drop();
            return false;
        }
        Off(_spot.outro_opponentTargetSpot);
        Off(_spot.introCinematic);
        Off(_spot.burnoutCinematic);
        Off(_spot.finishCinematic);
        Off(_spot.outroCinematic_1);
        if (_audio == null)
        {
            _audio = _holder.AddComponent<AudioSource>();
            _audio.playOnAwake = false;
        }
        _crowd = new RaceCrowd(_spot, root);
        _lens = _spot.depthOfField_;
        var framed = _spot.cinematicOverlay_ != null && _spot.cinematicOverlay_.gameObject.activeSelf;
        var barred = _spot.letterboxing != null && _spot.letterboxing.activeSelf;
        Unframe();
        _holder.SetActive(true);
        _log.LogInfo($"Watch: race {_route} set up for {_spectate.Target.Tag}, its 4:3 frame came {(framed ? "on" : "off")}, its bars {(barred ? "on" : "off")}");
        return true;
    }

    private void Unframe()
    {
        _spot.SetCinematicOverlayVisible(false);
        if (_spot.letterboxing != null)
            _spot.letterboxing.SetActive(false);
        // they say CINEMATIC_0 until an intro fills them in
        var texts = _spot.cinematic_texts;
        for (var i = 0; texts != null && i < texts.Length; i++)
            Off(texts[i]);
    }

    private static void Off(Component part)
    {
        if (part != null)
            part.gameObject.SetActive(false);
    }

    private void Enter(News news)
    {
        var late = Time.unscaledTime - news.At > LateSeconds;
        EndCinematic();
        _shown = news.Said;
        _shownAt = news.At;
        _sounded = _flagged = _launched = _resulted = _decided = false;
        _results.Close();
        _log.LogInfo($"Watch: {_shown.Stage}, round {_shown.Round}{(late ? ", late" : "")}");
        var god = GodConstant.Instance;
        switch (_shown.Stage)
        {
            case WatchedStage.Intro:
                StartCrowd(god);
                if (!late && _spot.introCinematic != null)
                {
                    _linedUp = false;
                    _spot.introCinematic.cinematic_angleCount = 0;
                    _spot.introCinematic.cinematic_angleProgress = 0f;
                    Texts();
                    Play(_spot.introCinematic, true);
                    Sound(_spot.race_introClip);
                    Wipe(god, 0.3f);
                }
                break;
            case WatchedStage.Burnout:
                StartCrowd(god);
                if (!late)
                    Play(_spot.burnoutCinematic, true);
                break;
            case WatchedStage.Countdown:
                _audio.Stop();
                StartCrowd(god);
                _crowd.SetStarterState(character_animController.CharacterMode.idle);
                break;
        }
    }

    private void Run(News news)
    {
        if (_playing != null && !_playing.cinematicInProgress)
            EndCinematic();
        if (_playing != null && _playing == _spot.introCinematic)
            RunIntro();
        var since = Time.unscaledTime - news.At;
        if (_shown.Stage == WatchedStage.Finish)
        {
            if ((news.Said.Extra & RaceNews.ResultsFlag) != 0 && !_resulted)
                ShowResults(news.Said);
            return;
        }
        if (_shown.Stage == WatchedStage.Racing && _startCrowd)
        {
            if (since > StarterSeconds && !_flagged)
            {
                _flagged = true;
                _crowd.SetStarterFlashlight(false);
            }
            if (since > CrowdSeconds)
                EndStartCrowd();
        }
        if (_shown.Stage != WatchedStage.Countdown)
            return;
        var clip = _shown.Second && _spot.race_coutdownSound_2 != null ? _spot.race_coutdownSound_2 : _spot.race_coutdownSound_1;
        if (clip == null)
            return;
        var length = clip.length * 0.95f;
        var into = since - _shown.SoundIn / 1000f;
        if (!_sounded && into >= 0f)
        {
            _sounded = true;
            if (into < length)
            {
                _audio.loop = false;
                _audio.clip = clip;
                _audio.time = into;
                _audio.Play();
            }
        }
        if (!_flagged && into >= length * 0.7f)
        {
            _flagged = true;
            _crowd.SetStarterState(character_animController.CharacterMode.race_start);
        }
        if (!_launched && into >= length + _shown.Extra / 1000f)
        {
            _launched = true;
            if (into < length + 1f + _shown.Extra / 1000f && _spot.race_launchSound != null)
                _audio.PlayOneShot(_spot.race_launchSound);
        }
    }

    private void ShowResults(RaceNews said)
    {
        _resulted = true;
        EndCinematic();
        var needed = said.Extra >> 8 & 15;
        _decided = needed > 0 && Math.Max(said.Extra & 15, said.Extra >> 4 & 15) >= needed;
        var racer = new WatchResults.Row(_spectate.Target.Name, said.SoundIn & ushort.MaxValue, said.Extra & 15);
        var rival = new WatchResults.Row(_rivalName, said.SoundIn >> 16 & ushort.MaxValue, said.Extra >> 4 & 15);
        _results.Show(said.Second ? racer : rival, said.Second ? rival : racer, needed);
        Wipe(GodConstant.Instance, 0.3f);
    }

    private void StartCrowd(GodConstant god)
    {
        if (_startCrowd)
            return;
        _startCrowd = true;
        Crowd(god, () =>
        {
            _crowd.EnsureStartCrowd(god);
            _crowd.StartAnims(false);
            _crowd.SetStarterState(character_animController.CharacterMode.idle_smokeCig);
        });
    }

    // the game picks the people from the race i'm in, watching there is none
    private void Crowd(GodConstant god, Action fill)
    {
        var mine = god.race_currentDetails;
        try
        {
            if (mine == null)
                god.race_currentDetails = new GodConstant.race_details
                {
                    race_isPvp = true,
                    raceId = (RaceId)_route,
                    race_aiRacerRep = _spectate.Rival()?.Stats?.Rep ?? 0,
                    race_meetspotCrew = CrowdCrew(),
                };
            fill();
        }
        catch (Exception e)
        {
            _log.LogWarning($"Watch: no crowd at the race: {e}");
        }
        finally
        {
            if (mine == null)
                god.race_currentDetails = null;
        }
    }

    private GodConstant.Race_Crews CrowdCrew()
    {
        var crews = new List<GodConstant.Race_Crews>();
        foreach (GodConstant.Race_Crews crew in Enum.GetValues(typeof(GodConstant.Race_Crews)))
            if (crew != GodConstant.Race_Crews.neutral && CharacterCrewPoolRegistry.TryGetPool(crew, out var pool) && pool != null)
                crews.Add(crew);
        return crews.Count > 0 ? crews[Math.Abs(_route) % crews.Count] : GodConstant.Race_Crews.neutral;
    }

    private void EndStartCrowd()
    {
        if (!_startCrowd)
            return;
        _startCrowd = false;
        _crowd.RecycleStartCrowd();
    }

    private void Texts()
    {
        var texts = _spot.cinematic_texts;
        for (var i = 0; texts != null && i < texts.Length; i++)
        {
            if (texts[i] == null)
                continue;
            texts[i].gameObject.SetActive(i == 0);
            if (i == 0)
                texts[i].SetText(_spectate.Rival() is { } rival ? $"{_spectate.Target.Name}\nVS\n{rival.Name}" : _spectate.Target.Name);
            else if (i == 1)
                texts[i].SetText(RaceCatalog.GetDisplayName((RaceId)_route));
        }
    }

    // same numbers as RaceHost.IntroAsync and ApplyLineUpDepthOfField
    private void RunIntro()
    {
        var progress = Mathf.Clamp01(_spot.introCinematic.cinematic_angleProgress);
        if (_spot.introCinematic.cinematic_angleCount == 0)
        {
            var pull = Mathf.Clamp01((progress - 0.2f) / 0.05f);
            _spot.DepthOfField = PostProcessDepthOfField.Bokeh(2f, 9f - 7f * pull, 25f);
            return;
        }
        if (_spot.introCinematic.cinematic_angleCount != 1)
            return;
        if (!_linedUp)
        {
            _linedUp = true;
            var texts = _spot.cinematic_texts;
            for (var i = 0; texts != null && i < texts.Length; i++)
                if (texts[i] != null)
                    texts[i].gameObject.SetActive(i == 1);
        }
        _spot.DepthOfField = PostProcessDepthOfField.Bokeh(1f + 8f * progress, 3f + progress, 30f + 50f * progress);
    }

    private void Play(cinematic_Generic cinematic, bool framed)
    {
        if (cinematic == null)
            return;
        _playing = cinematic;
        _focus = DrivingCamera.Current?.DepthOfField;
        _spot.SetListening(true);
        _spot.SetCameraActive(true);
        _spot.SetCinematicOverlayVisible(framed);
        if (_spot.letterboxing != null)
            _spot.letterboxing.SetActive(framed);
        cinematic.gameObject.SetActive(true);
        cinematic.startCinematic(true, false);
    }

    private void Sound(AudioClip clip)
    {
        if (clip == null)
            return;
        _audio.loop = false;
        _audio.clip = clip;
        _audio.time = 0f;
        _audio.Play();
    }

    private static void Wipe(GodConstant god, float seconds)
    {
        var ui = god?.UI_Data;
        if (ui != null)
            ui.StartCoroutine(ui.fadeFromBlack_screenWipe(seconds, false, "race", false));
    }

    private void EndCinematic()
    {
        if (_playing == null)
            return;
        var cut = _playing.cinematicInProgress;
        _playing.gameObject.SetActive(false);
        if (_playing == _spot.introCinematic)
            _spot.DepthOfField = _lens;
        _playing = null;
        _audio.Stop();
        _spot.SetCustomBlends(null);
        Unframe();
        _spot.SetListening(false);
        _spot.SetCameraActive(false);
        // a cutscene that's cut short leaves the game's screen the way it had it
        if (cut)
            Restore();
    }

    private void Restore()
    {
        var ui = GodConstant.Instance?.UI_cam;
        if (ui != null && ui.generalParent != null)
            ui.generalParent.alpha = 1f;
        PostProcessSystem.SetEffectWeight((PostProcessEffect)4, 0f);
        if (DrivingCamera.Current is { } camera)
        {
            camera.SetCinematicViewForced(false);
            camera.SetCustomBlends(null);
            if (_focus is { } focus)
                camera.DepthOfField = focus;
        }
        // its fade to black stops halfway with it
        Wipe(GodConstant.Instance, 0.3f);
    }

    private void Drop()
    {
        Part(LetRoadGo);
        if (_holder == null && _route == -1)
            return;
        Part(EndCinematic);
        // the people are the game's own pool, they'd be gone for good with the copy
        Part(() => _crowd?.RecycleAll());
        if (_holder != null)
            UnityEngine.Object.Destroy(_holder);
        _holder = null;
        _spot = null;
        _audio = null;
        _crowd = null;
        _playing = null;
        _startCrowd = _decided = false;
        _route = -1;
        _shown = default;
        _shownAt = 0f;
    }

    private void Part(Action part)
    {
        try
        {
            part();
        }
        catch (Exception e)
        {
            _log.LogWarning($"Watch: cleaning up the staging: {e.Message}");
        }
    }

    public string Describe() => $"{_shown.Stage} round {_shown.Round} route {_route} built {_holder != null} playing {Playing}, told {_told.Stage}";
}
#endif
