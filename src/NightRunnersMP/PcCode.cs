using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;
using NightRunnersMP.Shared;

namespace NightRunnersMP;

// hash of windows' own id, for bans. ranked servers only
internal static class PcCode
{
    private static string _server;
    private static byte[] _code;

    public static async Task<byte[]> For(string host, int port)
    {
        var server = $"{host}:{port}";
        if (_code != null && _server == server)
            return _code;
        if (ServerList.DefaultUrl.Length == 0 || !await ServerBrowser.Ranked(host, port))
            return null;
        _code = Make();
        _server = server;
        return _code;
    }

    private static byte[] Make()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        if (key?.GetValue("MachineGuid") is not string id || id.Length == 0)
            return null;
        using var sha = SHA256.Create();
        return sha.ComputeHash(Encoding.UTF8.GetBytes("NRMP pc " + id.ToLowerInvariant()));
    }
}
