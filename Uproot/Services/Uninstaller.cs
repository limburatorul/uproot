using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Windows.Management.Deployment;

namespace Uproot.Services;

public static class Commands
{
    /// <summary>
    /// A command line as file + arguments. Uninstall strings come quoted ("C:\x\unins000.exe" /x), bare
    /// (MsiExec.exe /X{...}) or unquoted with spaces in the path (C:\Program Files\x\uninst.exe /S), so the
    /// longest unquoted prefix that ends in .exe and exists wins over the first space.
    /// </summary>
    public static (string File, string Args) Split(string command)
    {
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            int end = command.IndexOf('"', 1);
            if (end > 0) return (command[1..end], command[(end + 1)..].Trim());
        }
        if (Paths.IsLocal(command))
        {
            for (int at = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); at > 0; at = command.IndexOf(".exe", at + 4, StringComparison.OrdinalIgnoreCase))
            {
                var file = command[..(at + 4)];
                if (at + 4 == command.Length || command[at + 4] == ' ')
                    if (File.Exists(file) || command.IndexOf(".exe", at + 4, StringComparison.OrdinalIgnoreCase) < 0) return (file, command[(at + 4)..].Trim());
            }
        }
        int space = command.IndexOf(' ');
        return space < 0 ? (command, "") : (command[..space], command[(space + 1)..].Trim());
    }
}

public static class Uninstaller
{
    public sealed record Result(bool Removed, string? Error);

    /// <summary>The command that will run for this app, as shown in the details and used by Run.</summary>
    public static string? CommandFor(InstalledApp app, bool quiet)
    {
        if (app.Kind == AppKind.Store) return null;
        if (app.MsiProductCode != null) return $"MsiExec.exe /X{app.MsiProductCode}" + (quiet ? " /qb /norestart" : "");
        if (quiet && app.QuietUninstallString != null) return app.QuietUninstallString;
        return app.UninstallString;
    }

    /// <summary>
    /// Runs the app's own uninstaller and waits for all of it: many hand off to a copy of themselves in %TEMP%
    /// (NSIS, Inno) and exit at once, so the first process ending means nothing. Everything it starts goes into a
    /// job object, and the wait ends when the job is empty — or when the entry is gone and a few seconds have
    /// passed (some uninstallers end by opening a web page, whose browser would otherwise keep the job alive), or
    /// when the user stops waiting.
    /// </summary>
    public static async Task<Result> Run(InstalledApp app, bool quiet, CancellationToken stopWaiting)
    {
        if (app.Kind == AppKind.Store)
        {
            try
            {
                var outcome = await new PackageManager().RemovePackageAsync(app.PackageFullName).AsTask(stopWaiting);
                return outcome.ExtendedErrorCode is { } e && e.HResult != 0 ? new(false, outcome.ErrorText) : new(true, null);
            }
            catch (OperationCanceledException) { return new(!Inventory.StillThere(app), null); }
            catch (Exception ex) { return new(false, ex.Message); }
        }

        var command = CommandFor(app, quiet);
        if (command == null) return new(false, app.IssueText ?? "It has no uninstaller.");
        var (file, args) = Commands.Split(Environment.ExpandEnvironmentVariables(command));

        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        try
        {
            Process process;
            try
            {
                process = Start(file, args, WorkingFolder(file));
            }
            catch (Win32Exception ex) { return new(false, $"Couldn't start {Path.GetFileName(file)}: {ex.Message}"); }
            // ponytail: a child started in the first instant, before the process joins the job, isn't waited for; the
            // registry check below still catches the end of the uninstall.
            if (!Updater.Store) AssignProcessToJobObject(job, process.Handle);
            // The Store copy's uninstaller runs outside the package, and its children leave any job Uproot makes:
            // they are followed by parent id instead.
            var tree = new HashSet<int> { process.Id };

            DateTime? goneSince = null;
            while (!stopWaiting.IsCancellationRequested)
            {
                if (Updater.Store ? !Alive(tree) : ActiveProcesses(job) == 0 && process.HasExited) break;
                if (!Inventory.StillThere(app)) { goneSince ??= DateTime.UtcNow; if (DateTime.UtcNow - goneSince > TimeSpan.FromSeconds(4)) break; }
                try { await Task.Delay(400, stopWaiting); } catch (OperationCanceledException) { }
            }
            return new(!Inventory.StillThere(app), null);
        }
        finally { CloseHandle(job); } // no KILL_ON_JOB_CLOSE: whatever it left running (a browser) keeps running
    }

    /// <summary>
    /// Starts a program as the website copy does. The Store copy starts it outside its package (desktop app breakaway):
    /// inside, an uninstaller's or a sister app's writes to AppData and HKCU would land in Uproot's private copy of
    /// them and never reach the real ones.
    /// </summary>
    internal static Process Start(string file, string args, string workingFolder, bool hidden = false)
    {
        if (!Updater.Store) return Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false, WorkingDirectory = workingFolder, CreateNoWindow = hidden })!;
        IntPtr size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        IntPtr list = Marshal.AllocHGlobal(size), policy = Marshal.AllocHGlobal(sizeof(int));
        bool initialized = false;
        try
        {
            // PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_ENABLE_PROCESS_TREE. Measured 27.11.2026 in a registered package: 0x01
            // puts the program and its children outside; 0x04 (BREAKAWAY_OVERRIDE) left their AppData writes virtualized.
            Marshal.WriteInt32(policy, 0x01);
            initialized = InitializeProcThreadAttributeList(list, 1, 0, ref size);
            if (!initialized || !UpdateProcThreadAttribute(list, 0, 0x00020012 /* PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY */, policy, sizeof(int), IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();
            var info = new StartupInfoEx { StartupInfo = new StartupInfo { cb = Marshal.SizeOf<StartupInfoEx>() }, AttributeList = list };
            if (!CreateProcess(null, new System.Text.StringBuilder($"\"{file}\" {args}"), IntPtr.Zero, IntPtr.Zero, false,
                    0x00080000 | 0x00000004 /* EXTENDED_STARTUPINFO_PRESENT | CREATE_SUSPENDED */ | (hidden ? 0x08000000u /* CREATE_NO_WINDOW */ : 0), IntPtr.Zero, workingFolder, ref info, out var started))
                throw new Win32Exception();
            var process = Process.GetProcessById(started.ProcessId); // still suspended, so it can't be gone yet
            ResumeThread(started.Thread);
            CloseHandle(started.Thread);
            CloseHandle(started.Process);
            return process;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
            Marshal.FreeHGlobal(policy);
        }
    }

    /// <summary>Adds the processes started by any process in the tree, including those whose parent has already exited
    /// (an uninstaller that hands off to a copy of itself), then says whether any of them still runs.</summary>
    // ponytail: ids of exited processes stay in the tree, so one reused by an unrelated process is waited for too.
    private static bool Alive(HashSet<int> tree)
    {
        var running = new List<(int Id, int Parent)>();
        IntPtr snapshot = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot == new IntPtr(-1)) return true; // can't tell: keep waiting, the registry check still ends it
        try
        {
            var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
            for (bool more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
                running.Add((entry.ProcessId, entry.ParentProcessId));
        }
        finally { CloseHandle(snapshot); }
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (var p in running)
                if (tree.Contains(p.Parent) && tree.Add(p.Id)) grew = true;
        }
        return running.Any(p => tree.Contains(p.Id));
    }

    private static string WorkingFolder(string file) =>
        Paths.IsLocal(file) && Path.GetDirectoryName(file) is { } dir && Directory.Exists(dir) ? dir : Environment.SystemDirectory;

    private static int ActiveProcesses(IntPtr job) =>
        QueryInformationJobObject(job, 1, out var info, Marshal.SizeOf<BasicAccounting>(), IntPtr.Zero) ? (int)info.ActiveProcesses : 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out BasicAccounting info, int length, IntPtr returned);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo StartupInfo; public IntPtr AttributeList; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string? application, System.Text.StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? folder, ref StartupInfoEx info, out ProcessInformation started);
    [DllImport("kernel32.dll")]
    private static extern uint ResumeThread(IntPtr thread);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public int Size, Usage, ProcessId;
        public IntPtr DefaultHeapId;
        public int ModuleId, Threads, ParentProcessId, BasePriority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, int processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
}
