using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Logging;
using PlanetJem.Core;
using PlanetJem.Customization;
using UnityEngine;
using House = homegarageSpot.HouseSaveID;

namespace NightRunnersMP;

// every car in the files, free, the way the dealer does it after a sale: build, then saveCar_firstTime
// into storage, then on to a garage the way the storage lot sends one. normal owned car so it stays in the save. save gets copied before the first one of the day
internal sealed class CarPicker
{
    private const float BuildTimeoutSeconds = 120f;
    private const float SaveTimeoutSeconds = 20f;
    private const float BuildDepth = 200f;
    private const string SaveFile = "SaveFile.es3";
    private const string BackupFile = "SaveFile.before-cars-{0:yyyyMMdd}.es3";

    private readonly ManualLogSource _log;
    private readonly RemoteCars _cars;
    private List<Row> _rows;
    private Remote _order;
    private bool _orderAuto;
    private House _orderTo;
    private GameObject _built;
    // someone else's car, on show while it gets saved
    private bool _onShow;
    private int _ownedBefore;
    private float _deadline;

    public string Status { get; private set; } = "Pick a car to add it to your garage";
    // garages you own, storage last
    public static List<Place> Places()
    {
        var list = new List<Place>();
        var god = GodConstant.Instance;
        if (god == null)
            return list;
        if (god.owned_homeGarages != null)
            foreach (var house in god.owned_homeGarages)
            {
                var spots = homegarageSpot.homegarage_getParkingSpaces(house);
                if (spots <= 0 || house is House._CAR_STORAGE or House._CURRENTLY_DRIVING || list.Any(p => p.House == house))
                    continue;
                // reads the owned cars back from the save, so count after it
                var open = god.GarageHasFreeSpace(house);
                var taken = 0;
                foreach (var car in god.allOwnedCars)
                    if (car.carStorageLocation == house)
                        taken++;
                list.Add(new Place(house, PlaceName(house), System.Math.Max(0, spots - taken), spots, open));
            }
        list.Add(new Place(House._CAR_STORAGE, PlaceName(House._CAR_STORAGE), 0, 0, true));
        return list;
    }

    private static string PlaceName(House house)
    {
        var name = PlanetJem.Localization.Locale.GetGarageName(house, false);
        return !string.IsNullOrEmpty(name) ? name : house == House._CAR_STORAGE ? "Car storage" : house.ToString().Replace('_', ' ').Trim();
    }

    // manual or auto for the next car
    public bool Auto { get; set; }

    public bool Busy => _order != null || _built != null;

    public CarPicker(ManualLogSource log, RemoteCars cars)
    {
        _log = log;
        _cars = cars;
    }

    public bool IsOwned(int model)
    {
        var owned = GodConstant.Instance?.allOwnedCars;
        if (owned == null)
            return false;
        foreach (var car in owned)
            if (car.modelType == CarKey.Model(model))
                return true;
        return false;
    }

    public void Owned(HashSet<car_carOrigin.ModelType> into)
    {
        into.Clear();
        var owned = GodConstant.Instance?.allOwnedCars;
        if (owned == null)
            return;
        foreach (var car in owned)
            into.Add(car.modelType);
    }

    // AI twins share a model with a player entry, and the starter entry isn't for sale
    public IReadOnlyList<Row> Rows
    {
        get
        {
            if (_rows != null)
                return _rows;
            var origins = GameMaster.CarOrigins;
            if (origins == null || origins.entries_ == null)
                return System.Array.Empty<Row>();

            var models = new SortedDictionary<string, Row>();
            for (var i = 0; i < origins.entries_.Count; i++)
            {
                var entry = origins.entries_[i];
                var data = entry.Data;
                if (data != null && !data.NotAPlayerCar && !entry.AiOnly && !CarKey.NoStockBuild(data.Model))
                    models[Title(data.Model)] = new Row
                    {
                        Model = CarKey.Make((int)data.Model, i), Name = Title(data.Model), FullName = FullName(data), Country = data.Country, Details = Details(data), Facts = Facts(data),
                        HasManual = data.TransGearCount > 0, HasAuto = data.TransGearCountAuto > 0,
                    };
            }
            _rows = models.Values.ToList();
            TellApart(_rows);
            return _rows;
        }
    }

    // ready is the same car already built, it gets saved as it stands and stays with whoever built it
    public void Pick(Row row, RCC_CarControllerV3 localCar, GameObject ready = null, House to = House._CAR_STORAGE)
    {
        if (Busy)
            return;
        _orderTo = to;
        if (GodConstant.Instance == null || localCar == null)
            Status = "Load into the game first";
        else if (!BackUpSave())
            Status = "Could not back up the save, no car added";
        else if (ready != null)
            SaveReady(row, ready);
        else
            Order(row, localCar);
    }

    // the owner of a ready car is done with it. true while it's still being saved, then it goes from here
    public bool Keep(GameObject car)
    {
        if (!_onShow || car != _built)
            return false;
        _onShow = false;
        car.transform.SetParent(null);
        Hide(car);
        return true;
    }

    public void Tick()
    {
        if (_built != null)
            WatchSave();
        else if (_order != null)
            WatchBuild();
    }

    private void SaveReady(Row row, GameObject car)
    {
        _orderAuto = WantsAuto(row);
        Status = $"Adding the {row.FullName} ({Gearbox(_orderAuto)})";
        _order = new Remote { Name = row.FullName, TrueModel = row.Model };
        _onShow = true;
        Save(car);
    }

    private bool WantsAuto(Row row) => row.HasAuto && (Auto || !row.HasManual);

    private void Order(Row row, RCC_CarControllerV3 localCar)
    {
        _orderAuto = WantsAuto(row);
        Status = $"Building the {row.FullName} ({Gearbox(_orderAuto)})";
        _deadline = Time.unscaledTime + BuildTimeoutSeconds;
        _order = new Remote
        {
            Name = row.FullName,
            TrueModel = row.Model,
            LocalPosition = localCar.transform.position + Vector3.down * BuildDepth,
            Built = Save,
        };
        _cars.Request(_order);
    }

    // queue drops orders that spawned the wrong model, ask again here
    private void WatchBuild()
    {
        if (_cars.HasFailed(_order.Model) || Time.unscaledTime >= _deadline)
        {
            Status = $"The game could not build the {_order.Name}, it was not added";
            _log.LogError(Status);
            _order = null;
            return;
        }
        _cars.Request(_order);
    }

    private void Save(GameObject car)
    {
        var god = GodConstant.Instance;
        var controller = car.GetComponent<RCC_CarControllerV3>();
        if (god == null || controller == null || controller.carLocal == null)
        {
            if (!_onShow)
                Object.Destroy(car);
            _onShow = false;
            Status = $"The game could not build the {_order.Name}, it was not added";
            _log.LogError(Status);
            _order = null;
            return;
        }

        if (!_onShow)
            Hide(car);
        // same flag the game's own spawn takes, it goes into the save with the rest of the car
        if (controller.carData != null)
            controller.carData.trans_isAutoGear = _orderAuto;
        controller.automaticGear = _orderAuto;
        _built = car;
        _ownedBefore = god.allOwnedCars.Count;
        _deadline = Time.unscaledTime + SaveTimeoutSeconds;
        god.StartCoroutine(god.saveCar_firstTime(controller.carLocal, false));
    }

    private static void Hide(GameObject car)
    {
        foreach (var renderer in car.GetComponentsInChildren<Renderer>(true))
            renderer.enabled = false;
    }

    private void WatchSave()
    {
        var god = GodConstant.Instance;
        var saved = god != null && god.allOwnedCars.Count > _ownedBefore;
        if (!saved && Time.unscaledTime < _deadline)
            return;

        if (saved)
        {
            var added = god.allOwnedCars[god.allOwnedCars.Count - 1];
            var saveId = added.saveID;
            var model = added.modelType;
            var place = SendTo(god, saveId);
            god.saveGame();
#if GAME_ONLINE
            FreeCars.Add(saveId, model);
#endif
            Status = $"Added the {_order.Name} ({Gearbox(_orderAuto)}), it is waiting in {PlaceName(place)}";
            if (place != _orderTo)
                Status += $". There was no room in {PlaceName(_orderTo)}";
        }
        else
        {
            Status = $"The game would not save the {_order.Name}, it was not added";
        }
        _log.LogInfo($"{Status} (model {_order.Model})");
        if (!_onShow)
            Object.Destroy(_built);
        _onShow = false;
        _built = null;
        _order = null;
    }

    // the game picks the free spot, and leaves the car in storage when there is none
    private House SendTo(GodConstant god, int saveId)
    {
        if (_orderTo != House._CAR_STORAGE && god.GarageHasFreeSpace(_orderTo))
            god.SetCarStorageLocation(saveId, _orderTo);
        foreach (var car in god.allOwnedCars)
            if (car.saveID == saveId)
                return car.carStorageLocation;
        return House._CAR_STORAGE;
    }

    // cars sitting in the storage lot, not the one you drive and not ones in a garage
    public List<Stored> InStorage()
    {
        var list = new List<Stored>();
        var god = GodConstant.Instance;
        if (god?.allOwnedCars == null)
            return list;
        foreach (var car in god.allOwnedCars)
            if (car.carStorageLocation == homegarageSpot.HouseSaveID._CAR_STORAGE && car.saveID != god.player_currentDrivingCarSaveID)
                list.Add(new Stored { SaveId = car.saveID, Name = Title(car.modelType) });
        return list;
    }

    // the game's own delete for a car's save, then off the owned list if it's still there. save gets copied once first, same as adding
    public void Delete(Stored car)
    {
        var god = GodConstant.Instance;
        if (god == null || _order != null || _built != null)
            return;
        if (!BackUpSave())
        {
            Status = "Could not back up the save, nothing deleted";
            return;
        }
        god.CarDeleteSave(car.SaveId, true);
        for (var i = god.allOwnedCars.Count - 1; i >= 0; i--)
            if (god.allOwnedCars[i].saveID == car.SaveId)
                god.allOwnedCars.RemoveAt(i);
        ES3.Save("allOwnedCars", god.allOwnedCars, god.es3_settings);
        god.saveGame();
        god.refreshCacheAfterSave();
        Status = $"Deleted the {car.Name} from car storage";
        _log.LogInfo($"{Status} (save {car.SaveId})");
    }

    private bool BackUpSave()
    {
        var folder = Application.persistentDataPath;
        var backup = Path.Combine(folder, string.Format(BackupFile, System.DateTime.Now));
        try
        {
            if (!File.Exists(backup))
                File.Copy(Path.Combine(folder, SaveFile), backup);
            return true;
        }
        catch (IOException e)
        {
            _log.LogError($"Save backup failed: {e.Message}");
            return false;
        }
    }

    public static string Gearbox(bool auto) => auto ? "automatic" : "manual";

    private static string FullName(CarOriginData data)
    {
        var name = PlanetJem.Localization.Locale.GetCarModelName(data.Model, data.ModelYear, false);
        if (!string.IsNullOrEmpty(name))
            return name;
        // no name from the game yet, so written the way it writes the others
        var words = Title(data.Model).Split(' ').Where(w => !IsYear(w)).Select((w, i) => i == 0 || w.Length > 5 ? w[..1] + w[1..].ToLowerInvariant() : w);
        var title = string.Join(" ", words);
        return data.ModelYear > 0 ? $"{title} ({data.ModelYear})" : title;
    }

    private static bool IsYear(string word) => word.Length == 4 && int.TryParse(word, out var year) && year is > 1900 and < 2100;

    // the game gives some versions of a car the same name, those get the words only their own model has
    private static void TellApart(List<Row> rows)
    {
        foreach (var same in rows.GroupBy(r => r.FullName, System.StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
        {
            var shared = same.Select(r => r.Name.Split(' ').AsEnumerable()).Aggregate((a, b) => a.Intersect(b)).ToHashSet();
            foreach (var row in same)
            {
                var own = string.Join(" ", row.Name.Split(' ').Where(w => !shared.Contains(w) && !row.FullName.Split(' ').Contains(w, System.StringComparer.OrdinalIgnoreCase)));
                if (own.Length == 0)
                    continue;
                var year = row.FullName.LastIndexOf(" (", System.StringComparison.Ordinal);
                row.FullName = year < 0 ? $"{row.FullName} {own}" : row.FullName.Insert(year, " " + own);
            }
        }
    }

    private static string Title(car_carOrigin.ModelType model) =>
        model.ToString().Replace("_TEMP_NAME", "").Replace('_', ' ').ToUpperInvariant();

    // right off the catalog entry, so no car has to load for the list. stock numbers, what the car comes with
    private static string Details(CarOriginData data)
    {
        var parts = new List<string>();
        if (data.ModelYear > 0)
            parts.Add(data.ModelYear.ToString());
        parts.Add(data.StockDrivetrain.ToString());
        parts.Add(data.EnginePosition.ToString().Replace('_', ' ').ToLowerInvariant() + " engine");
        if (data.TransGearCount > 0)
            parts.Add($"{data.TransGearCount} speed manual");
        if (data.TransGearCountAuto > 0)
            parts.Add($"{data.TransGearCountAuto} speed auto");
        var engine = StockEngine(data);
        if (engine != null)
            parts.Add(engine);
        return string.Join("  |  ", parts);
    }

    private static (string, string)[] Facts(CarOriginData data)
    {
        var position = data.EnginePosition switch
        {
            car_carOrigin.CarEnginePosition.REAR => "rear",
            car_carOrigin.CarEnginePosition.MID_REAR => "mid",
            car_carOrigin.CarEnginePosition.FRONT_MID => "front mid",
            _ => "front",
        };
        var gears = new List<string>();
        if (data.TransGearCount > 0)
            gears.Add($"{data.TransGearCount} speed manual");
        if (data.TransGearCountAuto > 0)
            gears.Add($"{data.TransGearCountAuto} speed auto");
        return new[]
        {
            ("Year", data.ModelYear > 0 ? data.ModelYear.ToString() : "-"),
            ("Drive", $"{data.StockDrivetrain}, {position} engine"),
            ("Engine", StockEngine(data) ?? "-"),
            ("Gearbox", gears.Count > 0 ? string.Join(" / ", gears) : "-"),
        };
    }

    private static string StockEngine(CarOriginData data)
    {
        if (data.Engines == null)
            return null;
        foreach (var engine in data.Engines)
            if (engine != null && engine.Present)
                return string.IsNullOrEmpty(engine.SpecLabel) ? engine.Type.ToString().Replace('_', ' ') : engine.SpecLabel;
        return null;
    }

    internal sealed record Place(House House, string Name, int Free, int Spots, bool Open);

    internal sealed class Stored
    {
        public int SaveId;
        public string Name;
    }

    internal sealed class Row
    {
        public int Model;
        public string Name;
        public string FullName;
        public car_carOrigin.CountryOfOrigin Country;
        public string Details;
        public (string Label, string Value)[] Facts;
        public bool HasManual;
        public bool HasAuto;
    }
}
