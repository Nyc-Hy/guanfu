using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Guanfu.Infrastructure;

/// <summary>服务端的内部入口。收到启动信号后才执行插件，确保运行边界已经建立。</summary>
public static class PluginProcessHost
{
    public const string Switch = "--guanfu-plugin-host";
    internal const byte Ready = 1;
    internal const byte Start = 2;

    public static int Run(string[] command)
    {
        try
        {
            if (command is not [var directory, var executable, ..])
            {
                return 1;
            }

            if (!OperatingSystem.IsWindows() && setsid() < 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            using (var output = Console.OpenStandardOutput())
            {
                output.WriteByte(Ready);
                output.Flush();
            }

            using (var input = Console.OpenStandardInput())
            {
                if (input.ReadByte() != Start)
                {
                    return 1;
                }
            }

            if (OperatingSystem.IsWindows())
            {
                return WindowsPluginProcess.Run(directory, command[1..]);
            }

            var path = ResolveUnixCommand(executable);
            if (chdir(directory) < 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            // 让插件接管这一进程及其管道。进程组仍用同一个 ID，原宿主的文件描述符随 exec 关闭。
            execv(path, [.. command[1..], null]);
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or ArgumentException)
        {
            // 宿主是个中转进程：父进程按 UTF-8 读它的标准错误。
            // 走 Console.Error.WriteLine 的话，中文 Windows 上会按 GBK 编码，父进程解出来就是乱码。
            var message = Encoding.UTF8.GetBytes($"无法启动插件进程。{ex.Message}\n");
            using var error = Console.OpenStandardError();
            error.Write(message, 0, message.Length);
            error.Flush();
            return 1;
        }
    }

    private static string ResolveUnixCommand(string executable)
    {
        if (Path.IsPathFullyQualified(executable))
        {
            return executable;
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            var candidate = Path.GetFullPath(Path.Combine(directory, executable));
            if (File.Exists(candidate) && access(candidate, 1) == 0)
            {
                return candidate;
            }
        }

        throw new Win32Exception($"在 PATH 中找不到可执行命令「{executable}」。");
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int setsid();

    [DllImport("libc", SetLastError = true)]
    private static extern int chdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("libc")]
    private static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int execv([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string?[] arguments);
}
