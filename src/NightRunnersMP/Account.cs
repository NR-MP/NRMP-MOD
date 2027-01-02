using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BepInEx.Logging;
using NightRunnersMP.Shared;

namespace NightRunnersMP;

// the website account this game is signed in to. the website hands out a token once, and a short ticket per server from then on
internal static class Account
{
    private const string FileName = "nrmp-account.bin";
    private const string DeviceLabel = "Night Runners";
    private const int DefaultPollSeconds = 2;
    private const float FailedPollSeconds = 5f;

    private static string _file;
    private static string _token;
    private static string _secret;
    private static float _nextPoll;
    private static float _expiresAt;
    private static int _pollSeconds = DefaultPollSeconds;
    private static Task<(string Code, string Url, string Secret, int Poll, int Seconds)> _starting;
    private static Task<(HttpStatusCode Status, string Token, int Terms)> _polling;
    private static Task<(HttpStatusCode Status, string Text)> _naming;
    // signed in with steam but no account yet, the rules version to agree to. 0 = there is an account
    private static int _signup;
    private static Task<(HttpStatusCode Status, string Text)> _prestige;
    private static Task<(string Token, HttpStatusCode Status, int Terms)> _checking;
    private static bool _checked;

    public static bool SignedIn => _token != null && _signup == 0;

    public static bool Linking => _secret != null || _starting != null;

    public static bool NeedsName => _token != null && _signup != 0;

    public static bool Naming => _naming != null;

    // "" while the website is still being asked for it
    public static string Code { get; private set; } = "";

    public static string Url { get; private set; } = "";

    // why the last sign-in stopped, for the sign-in screen
    public static string Problem { get; private set; } = "";

    public static string TicketProblem { get; private set; } = "";

    public static void Load(string folder, ManualLogSource log)
    {
        _file = Path.Combine(folder, FileName);
        try
        {
            if (File.Exists(_file))
                _token = Encoding.UTF8.GetString(Unprotect(File.ReadAllBytes(_file)));
        }
        catch (Exception e)
        {
            log.LogWarning($"Couldn't read the saved sign-in, sign in again with /link: {e.Message}");
        }
    }

    public static void Link(Action<string> say)
    {
        if (ServerList.DefaultUrl.Length == 0 || Linking)
            return;
        say("Asking the website for a sign-in code");
        Problem = Code = Url = "";
        _polling = null;
        _starting = Task.Run(async () =>
        {
            using var answer = await Web.Send("sign-in code", () => Ask(HttpMethod.Post, "/v1/link", null, new { device = DeviceLabel }));
            answer.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return (root.GetProperty("code").GetString(), root.GetProperty("url").GetString(), root.GetProperty("secret").GetString(),
                root.TryGetProperty("poll", out var poll) ? poll.GetInt32() : DefaultPollSeconds, (int)(root.GetProperty("expires").GetInt64() - now));
        });
    }

    public static void CancelLink()
    {
        _starting = null;
        _secret = null;
        _polling = null;
        Problem = "";
    }

    // asks the website once if the saved sign-in still works and has a name
    public static void Check()
    {
        var token = _token;
        if (_checked || token == null || ServerList.DefaultUrl.Length == 0)
            return;
        _checked = true;
        _checking = Task.Run(async () =>
        {
            using var answer = await Web.Send("sign-in check", () => Ask(HttpMethod.Get, "/v1/me", token));
            if (!answer.IsSuccessStatusCode)
                return (token, answer.StatusCode, 0);
            using var doc = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
            return (token, answer.StatusCode, SignupTerms(doc.RootElement));
        });
    }

    private static int SignupTerms(JsonElement root) =>
        !root.TryGetProperty("signup", out var signup) || signup.ValueKind != JsonValueKind.True ? 0
        : root.TryGetProperty("terms", out var terms) && terms.TryGetInt32(out var version) ? Math.Max(1, version) : 1;

    public static void OpenBrowser(string url)
    {
        try
        {
            UnityEngine.Application.OpenURL(url);
        }
        catch (Exception)
        {
        }
    }

    public static void Forget(Action<string> say)
    {
        var token = _token;
        _token = null;
        _secret = null;
        TicketProblem = "";
        try
        {
            File.Delete(_file);
        }
        catch (IOException)
        {
        }
        if (token == null)
        {
            say("This game isn't signed in");
            return;
        }
        say("Signed out. It counts from your next join");
        Task.Run(async () =>
        {
            using var answer = await Web.Send("sign-out", () => Ask(HttpMethod.Delete, "/v1/link", token));
        });
    }

    // true once, when the sign-in went through
    public static bool Tick(float now, Action<string> say)
    {
        if (_checking is { IsCompleted: true })
        {
            var checking = _checking;
            _checking = null;
            if (checking.IsCompletedSuccessfully && checking.Result.Token == _token)
            {
                if (checking.Result.Status == HttpStatusCode.Unauthorized)
                    _token = null;
                else if (checking.Result.Status == HttpStatusCode.OK)
                    _signup = checking.Result.Terms;
            }
        }
        if (_starting is { IsCompleted: true })
        {
            var starting = _starting;
            _starting = null;
            if (!starting.IsCompletedSuccessfully)
            {
                var full = starting.Exception?.GetBaseException() is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests };
                Problem = full ? "Too many sign-ins waiting from your address, try again in a few minutes" : "Couldn't reach the website, try again in a bit";
                say(full ? Problem : "Couldn't reach the website for a sign-in code, try /link again in a bit");
                return false;
            }
            var link = starting.Result;
            _secret = link.Secret;
            _pollSeconds = Math.Clamp(link.Poll, 1, 30);
            _nextPoll = now + _pollSeconds;
            _expiresAt = now + link.Seconds;
            say($"Open {SafeText.Clean(link.Url, 120)} and approve this game. Your code is {SafeText.Clean(link.Code, 12)}");
            Code = SafeText.Clean(link.Code, 12);
            Url = link.Url;
            OpenBrowser(Url);
        }
        if (_prestige is { IsCompleted: true })
        {
            var prestige = _prestige;
            _prestige = null;
            say(!prestige.IsCompletedSuccessfully ? "Couldn't reach the website"
                : prestige.Result.Status == HttpStatusCode.OK ? "Prestige claimed. It shows after your next sign-in to a server"
                : prestige.Result.Status == HttpStatusCode.Conflict ? $"Prestige needs {RepRules.PerPrestige} rep and stops at {RepRules.MaxPrestige}"
                : "The website said no, sign in again with /link");
        }
        if (_naming is { IsCompleted: true })
        {
            var naming = _naming;
            _naming = null;
            if (naming.IsCompletedSuccessfully && naming.Result.Status == HttpStatusCode.OK)
            {
                _signup = 0;
                say("Account made");
                return true;
            }
            Problem = !naming.IsCompletedSuccessfully ? "Couldn't reach the website, try the name again"
                : naming.Result.Text.Length > 0 ? $"The website said: {SafeText.Clean(naming.Result.Text, 120)}" : "The website didn't take that name, try another";
            say(Problem);
        }
        if (_secret == null)
            return false;
        if (_polling is { IsCompleted: true })
        {
            var polling = _polling;
            _polling = null;
            if (polling.IsCompletedSuccessfully && polling.Result.Status == HttpStatusCode.OK && polling.Result.Token != null)
            {
                _secret = null;
                _token = polling.Result.Token;
                TicketProblem = "";
                try
                {
                    File.WriteAllBytes(_file, Protect(Encoding.UTF8.GetBytes(_token)));
                }
                catch (Exception e)
                {
                    say($"Signed in, but it couldn't be saved for next time: {e.Message}");
                }
                _signup = polling.Result.Terms;
                if (_signup == 0)
                {
                    say("Signed in with your NRMP account");
                    return true;
                }
                say("Signed in. Pick the name others see with /name <name>. Making the account means agreeing to the NRMP rules on the website");
                return false;
            }
            if (polling.IsCompletedSuccessfully && polling.Result.Status == HttpStatusCode.Gone)
            {
                _secret = null;
                Problem = "The code ran out or was refused on the website";
                say("The sign-in code ran out or was refused, /link gets a new one");
                return false;
            }
            _nextPoll = Math.Max(_nextPoll, now + (polling.IsCompletedSuccessfully && polling.Result.Status == HttpStatusCode.Accepted ? 0f : FailedPollSeconds));
        }
        if (now >= _expiresAt)
        {
            _secret = null;
            Problem = "The code ran out";
            say("The sign-in code ran out, /link gets a new one");
            return false;
        }
        if (_polling != null || now < _nextPoll)
            return false;
        _nextPoll = now + _pollSeconds;
        var secret = _secret;
        _polling = Task.Run(async () =>
        {
            // the token only comes once
            using var answer = await Web.Send("sign-in approval", () => Ask(HttpMethod.Post, "/v1/link/poll", null, new { secret }), false);
            if (answer.StatusCode != HttpStatusCode.OK)
                return (answer.StatusCode, (string)null, 0);
            using var doc = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
            return (answer.StatusCode, doc.RootElement.GetProperty("token").GetString(), SignupTerms(doc.RootElement));
        });
        return false;
    }

    // "" = join as a guest
    public static Task<string> Ticket(string host, int port)
    {
        var token = _token;
        if (token == null || ServerList.DefaultUrl.Length == 0)
            return Task.FromResult("");
        TicketProblem = "";
        return Task.Run(async () =>
        {
            try
            {
                using var answer = await Web.Send("join ticket", () => Ask(HttpMethod.Post, "/v1/tickets", token, new { host, port }));
                if (answer.StatusCode == HttpStatusCode.Unauthorized)
                    _token = null;
                // this game has no account yet
                if (answer.StatusCode == HttpStatusCode.Conflict)
                    _signup = 1;
                if (!answer.IsSuccessStatusCode)
                {
                    TicketProblem = answer.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized => "Your sign-in doesn't work anymore, /link signs you in again",
                        HttpStatusCode.Conflict => "Your account has no name yet, pick one with /name <name>",
                        HttpStatusCode.Forbidden => "The website didn't let your account in",
                        _ => $"The website couldn't sign you in (error {(int)answer.StatusCode}), leave and join again to retry",
                    };
                    return "";
                }
                using var doc = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
                var ticket = doc.RootElement.GetProperty("ticket").GetString() ?? "";
                return ticket.Length <= Protocol.MaxTicketLength ? ticket : "";
            }
            catch (Exception)
            {
                TicketProblem = "Couldn't reach the website to sign you in, leave and join again to retry";
                return "";
            }
        });
    }

    public static void Name(string name, Action<string> say)
    {
        var token = _token;
        if (token == null || _signup == 0)
        {
            say(token == null ? "Sign in with /link first" : "Your account has a name already, change it on the website");
            return;
        }
        if (name.Length == 0 || _naming != null)
        {
            say("/name <name>");
            return;
        }
        Problem = "";
        var terms = _signup;
        _naming = Task.Run(async () =>
        {
            using var answer = await Web.Send("account name", () => Ask(HttpMethod.Post, "/v1/me", token, new { name, flag = "", terms }), false);
            if (answer.IsSuccessStatusCode)
                return (HttpStatusCode.OK, "");
            using var doc = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
            return (answer.StatusCode, doc.RootElement.TryGetProperty("error", out var error) ? error.GetString() ?? "" : "");
        });
    }

    public static void Prestige(Action<string> say)
    {
        var token = _token;
        if (token == null)
        {
            say("Sign in with /link first");
            return;
        }
        if (_prestige != null)
            return;
        _prestige = Task.Run(async () =>
        {
            using var answer = await Web.Send("prestige", () => Ask(HttpMethod.Post, "/v1/me/prestige", token), false);
            return (answer.StatusCode, "");
        });
    }

    private static HttpRequestMessage Ask(HttpMethod method, string path, string token, object body = null)
    {
        var request = new HttpRequestMessage(method, ServerList.DefaultUrl + path);
        if (token != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return request;
    }

    // tied to this windows user, the file is no use copied to another pc
    private static byte[] Protect(byte[] plain) => Crypt(plain, true);

    private static byte[] Unprotect(byte[] sealedBytes) => Crypt(sealedBytes, false);

    private static byte[] Crypt(byte[] bytes, bool protect)
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = bytes.Length, Data = handle.AddrOfPinnedObject() };
            var ok = protect
                ? CryptProtectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out output);
            if (!ok)
                throw new IOException($"windows error {Marshal.GetLastWin32Error()}");
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            LocalFree(output.Data);
            return result;
        }
        finally
        {
            handle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
