using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Guanfu.Infrastructure;

internal static class WindowsPluginProcess
{
    internal static SafeFileHandle CreateJob(SafeProcessHandle host)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var limits = new JobLimits { Basic = new BasicJobLimits { Flags = 0x00002000 } }; // KILL_ON_JOB_CLOSE
        if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>()) ||
            !AssignProcessToJobObject(job, host))
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error);
        }

        return job;
    }

    internal static int Run(string directory, string[] command)
    {
        var startup = new StartupInfo
        {
            Size = Marshal.SizeOf<StartupInfo>(),
            Flags = 0x00000100, // STARTF_USESTDHANDLES
            StandardInput = GetStdHandle(-10),
            StandardOutput = GetStdHandle(-11),
            StandardError = GetStdHandle(-12)
        };
        var commandLine = new StringBuilder();
        foreach (var argument in command)
        {
            if (commandLine.Length > 0)
            {
                commandLine.Append(' ');
            }

            AppendArgument(commandLine, argument);
        }

        // 使用显式标准流，插件和宿主之间保持原始字节流，无需复制三条管道。
        if (!CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, true, 0x08000000 /* CREATE_NO_WINDOW */,
                IntPtr.Zero, directory, ref startup, out var process))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        using var plugin = new SafeProcessHandle(process.Process, ownsHandle: true);
        using var thread = new SafeFileHandle(process.Thread, ownsHandle: true);
        // 只让插件持有这一端，使它提前关闭 stdin 时调用方能收到断管错误。
        new SafeFileHandle(startup.StandardInput, ownsHandle: true).Dispose();
        if (WaitForSingleObject(plugin, uint.MaxValue) != 0 || !GetExitCodeProcess(plugin, out var exitCode))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return exitCode;
    }

    private static void AppendArgument(StringBuilder commandLine, string argument)
    {
        commandLine.Append('"');
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            commandLine.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes);
            commandLine.Append(character);
            backslashes = 0;
        }

        commandLine.Append('\\', backslashes * 2).Append('"');
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicJobLimits
    {
        public long PerProcessUserTime, PerJobUserTime;
        public uint Flags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicJobLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedCount;
        public IntPtr ReservedBytes, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass,
        ref JobLimits information, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string? application, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string? directory,
        ref StartupInfo startup, out ProcessInfo process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeout);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int exitCode);
}
