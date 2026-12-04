namespace Threadsmith.App;

using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>Best-effort identification of the shell that launched the interactive process.</summary>
internal static class ResumeShellDetection
{
    /// <summary>Captures the launch shell before a short-lived parent can exit.</summary>
    internal static (ResumeShell Shell, string Label) Capture()
    {
        // Inspect a bounded ancestor chain while tolerating parents that have already exited.
        var parent = GetParentProcessId();
        for (var depth = 0; depth < 3 && parent > 0; depth++)
        {
            // Read the observed process name without assuming the parent is still alive.
            string name;
            try
            {
                using var process = Process.GetProcessById(parent);
                name = process.ProcessName;
            }
            catch (ArgumentException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                break;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                break;
            }

            // Return recognized or explicitly unsupported shells before crossing a launcher.
            var shell = Identify(name, OperatingSystem.IsWindows());
            if (shell.Shell != ResumeShell.Unknown || shell.Label.Length > 0)
            {
                return shell;
            }

            // Only cross a known dotnet launcher, not arbitrary unrelated ancestors.
            if (!name.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            parent = GetParentProcessId(parent);
        }

        return (ResumeShell.Unknown, string.Empty);
    }

    /// <summary>Classifies an observed process without guessing from terminal or environment.</summary>
    internal static (ResumeShell Shell, string Label) Identify(string processName, bool windows)
    {
        var name = Path.GetFileNameWithoutExtension(processName).ToLowerInvariant();
        return name switch
        {
            "cmd" when windows => (ResumeShell.Cmd, "Command Prompt"),
            "powershell" => (ResumeShell.PowerShell, "Windows PowerShell"),
            "pwsh" => (ResumeShell.PowerShell, "PowerShell"),
            "sh" or "bash" or "dash" or "zsh" when !windows => (ResumeShell.Posix, name),
            "fish" or "nu" or "tcsh" or "csh" => (ResumeShell.Unknown, $"unsupported shell: {name}"),
            "bash" or "sh" or "zsh" when windows => (ResumeShell.Unknown, $"unsupported shell: {name}"),
            _ => (ResumeShell.Unknown, string.Empty),
        };
    }

    private static int GetParentProcessId(int processId = 0)
    {
        // Enumerate the Windows process snapshot with guaranteed handle cleanup.
        if (OperatingSystem.IsWindows())
        {
            var snapshot = CreateToolhelp32Snapshot(2, 0);
            if (snapshot == (nint)(-1))
            {
                return 0;
            }

            try
            {
                var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
                if (Process32First(snapshot, ref entry))
                {
                    do
                    {
                        if (entry.ProcessId == (uint)(processId == 0 ? Environment.ProcessId : processId))
                        {
                            return (int)entry.ParentProcessId;
                        }
                    }
                    while (Process32Next(snapshot, ref entry));
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }

            return 0;
        }

        // The current process has a direct Unix parent lookup.
        if (processId == 0)
        {
            return GetPpid();
        }

        // Linux exposes the dotnet intermediary's parent; its comm field can contain spaces.
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var stat = File.ReadAllText($"/proc/{processId}/stat");
                var end = stat.LastIndexOf(')');
                if (end >= 0)
                {
                    var fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (fields.Length > 1 && int.TryParse(fields[1], out var parent))
                    {
                        return parent;
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Executable;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("libc", EntryPoint = "getppid")]
    private static extern int GetPpid();
}
