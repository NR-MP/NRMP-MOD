#if GAME_ONLINE
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NightRunnersMP;

// test builds only: writes where the game was when it hit an access violation, the game's own handler never gets to
internal static unsafe class CrashTrace
{
    private const uint AccessViolation = 0xC0000005;
    private const int RspOffset = 0x98;
    private const int StackWords = 600;
    private const int MaxReports = 3;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Handler(IntPtr* info);

    [DllImport("kernel32.dll")]
    private static extern IntPtr AddVectoredExceptionHandler(uint first, IntPtr handler);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string name);

    private static Handler _handler;
    private static string _path;
    private static string _log;
    private static long _base;
    private static int _reports;

    public static void Install(string folder)
    {
        _path = Path.Combine(folder, "nrmp-crash.txt");
        _log = Path.Combine(folder, "LogOutput.log");
        _base = GetModuleHandleW("GameAssembly.dll").ToInt64();
        _handler = OnException;
        AddVectoredExceptionHandler(1, Marshal.GetFunctionPointerForDelegate(_handler));
    }

    private static int OnException(IntPtr* info)
    {
        try
        {
            var record = (byte*)info[0];
            if (*(uint*)record != AccessViolation || _reports >= MaxReports)
                return 0;
            _reports++;
            var address = *(long*)(record + 16);
            var text = new StringBuilder($"{DateTime.Now:HH:mm:ss} access violation at GameAssembly+{address - _base:X}\n");
            var stack = *(long**)((byte*)info[1] + RspOffset);
            for (var i = 0; i < StackWords; i++)
            {
                var offset = stack[i] - _base;
                // anything that looks like a return address into the game
                if (offset > 0x1000 && offset < 0x8000000)
                    text.Append($"  {offset:X}\n");
            }
            File.AppendAllText(_path, text.ToString());
            // the next start overwrites the log, and that is the one that says what led up to this
            if (_reports == 1)
            {
                using var from = new FileStream(_log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var to = new FileStream(Path.ChangeExtension(_path, ".log"), FileMode.Create);
                from.CopyTo(to);
            }
        }
        catch
        {
        }
        return 0;
    }
}
#endif
