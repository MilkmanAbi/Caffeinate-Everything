// Task Scheduler integration (per-user tasks in the \Caffeinate\ folder; no admin needed) and the
// windowless agent executable those tasks launch.

using System.Diagnostics;
using System.Security;
using System.Text;

namespace Caffeinate;

internal static class Tasks
{
    public const string Folder = @"\Caffeinate\";

    public static void Register(string name, string xml)
    {
        string file = Path.Combine(Path.GetTempPath(), $"caffeinate-{Guid.NewGuid():N}.xml");
        File.WriteAllText(file, xml, Encoding.Unicode);
        try
        {
            var (code, output) = SchTasks("/create", "/tn", Folder + name, "/xml", file, "/f");
            if (code != 0) throw new InvalidOperationException($"could not create scheduled task {name}: {output.Trim()}");
        }
        finally { File.Delete(file); }
    }

    public static void Delete(string name) => SchTasks("/delete", "/tn", Folder + name, "/f");

    public static bool Exists(string name) => SchTasks("/query", "/tn", Folder + name).Code == 0;

    public static (int Code, string Output) SchTasks(params string[] args)
    {
        var psi = new ProcessStartInfo("schtasks.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }

    /// Account name for logon/unlock triggers (a trigger without one would need admin rights).
    public static string CurrentUser => $@"{Environment.UserDomainName}\{Environment.UserName}";

    public static string Esc(string s) => SecurityElement.Escape(s) ?? "";

    public static string Local(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss");

    public static string Xml(string description, IEnumerable<string> triggers, string arguments, bool wakeToRun,
        string instances = "Parallel") => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>{Esc(description)}</Description></RegistrationInfo>
          <Triggers>
            {string.Join("\n    ", triggers)}
          </Triggers>
          <Principals>
            <Principal id="Author"><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>{instances}</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <AllowHardTerminate>true</AllowHardTerminate>
            <StartWhenAvailable>true</StartWhenAvailable>
            <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
            <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
            <AllowStartOnDemand>true</AllowStartOnDemand>
            <Enabled>true</Enabled>
            <Hidden>false</Hidden>
            <RunOnlyIfIdle>false</RunOnlyIfIdle>
            <DisallowStartOnRemoteAppSession>false</DisallowStartOnRemoteAppSession>
            <UseUnifiedSchedulingEngine>true</UseUnifiedSchedulingEngine>
            <WakeToRun>{(wakeToRun ? "true" : "false")}</WakeToRun>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
            <Priority>7</Priority>
          </Settings>
          <Actions Context="Author">
            <Exec><Command>{Esc(Agent.Install())}</Command><Arguments>{Esc(arguments)}</Arguments></Exec>
          </Actions>
        </Task>
        """;

    public static string TimeTrigger(DateTime local) =>
        $"<TimeTrigger><StartBoundary>{Local(local)}</StartBoundary><Enabled>true</Enabled></TimeTrigger>";

    public static string WeeklyTrigger(DateTime firstLocal, Days days)
    {
        var names = Enum.GetValues<DayOfWeek>().Where(d => days.Includes(d)).Select(d => $"<{d}/>");
        return $"<CalendarTrigger><StartBoundary>{Local(firstLocal)}</StartBoundary><Enabled>true</Enabled>" +
               $"<ScheduleByWeek><DaysOfWeek>{string.Concat(names)}</DaysOfWeek><WeeksInterval>1</WeeksInterval>" +
               "</ScheduleByWeek></CalendarTrigger>";
    }

    public static string LogonTrigger() =>
        $"<LogonTrigger><Enabled>true</Enabled><UserId>{Esc(CurrentUser)}</UserId></LogonTrigger>";

    public static string UnlockTrigger() =>
        $"<SessionStateChangeTrigger><Enabled>true</Enabled><StateChange>SessionUnlock</StateChange>" +
        $"<UserId>{Esc(CurrentUser)}</UserId></SessionStateChangeTrigger>";

    public static string RepeatingTrigger(TimeSpan every) =>
        $"<TimeTrigger><Repetition><Interval>PT{(int)every.TotalMinutes}M</Interval>" +
        $"<StopAtDurationEnd>false</StopAtDurationEnd></Repetition>" +
        $"<StartBoundary>{Local(Clock.Now.AddMinutes(1))}</StartBoundary><Enabled>true</Enabled></TimeTrigger>";
}

/// The windowless twin of caffeinate.exe that scheduled tasks run: the same bytes with the PE subsystem
/// switched from console to GUI, so a task firing at 23:00 doesn't flash a console window.
internal static class Agent
{
    public static string PathName => Path.Combine(State.Home, "bin", "caffeinate-agent.exe");

    private static string? _installed;

    public static string Install()
    {
        if (_installed is not null) return _installed;
        string self = Environment.ProcessPath ?? throw new InvalidOperationException("cannot locate caffeinate.exe");
        if (string.Equals(Path.GetFullPath(self), Path.GetFullPath(PathName), StringComparison.OrdinalIgnoreCase))
            return _installed = PathName;

        Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
        if (!IsCurrent(self))
        {
            string tmp = PathName + ".new";
            File.Copy(self, tmp, overwrite: true);
            using (var f = new FileStream(tmp, FileMode.Open, FileAccess.ReadWrite))
            {
                f.Position = SubsystemOffset(f);
                f.Write([2, 0]);                // IMAGE_SUBSYSTEM_WINDOWS_GUI
            }
            try { File.Move(tmp, PathName, overwrite: true); }
            catch (IOException) when (File.Exists(PathName))
            {
                // The agent is running right now; it is still compatible, so keep using it.
                File.Delete(tmp);
                Log.Write("agent is in use; kept the existing copy");
            }
        }
        return _installed = PathName;
    }

    /// Is the installed agent this exe apart from its subsystem field? Compared in small pieces: this runs
    /// at the start of a hold, and memory used here would stay with the process for as long as it holds.
    private static bool IsCurrent(string self)
    {
        if (!File.Exists(PathName)) return false;
        using var a = new FileStream(self, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        using var b = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        if (a.Length != b.Length) return false;
        long subsystem = SubsystemOffset(a);
        a.Position = 0;
        var bufA = new byte[32 * 1024];
        var bufB = new byte[32 * 1024];
        for (long pos = 0; pos < a.Length;)
        {
            int n = (int)Math.Min(bufA.Length, a.Length - pos);
            a.ReadExactly(bufA, 0, n);
            b.ReadExactly(bufB, 0, n);
            for (int i = 0; i < 2; i++)
            {
                long at = subsystem + i - pos;
                if (at >= 0 && at < n) bufA[at] = (byte)(i == 0 ? 2 : 0);
            }
            if (!bufA.AsSpan(0, n).SequenceEqual(bufB.AsSpan(0, n))) return false;
            pos += n;
        }
        return true;
    }

    private static long SubsystemOffset(FileStream f)
    {
        Span<byte> b = stackalloc byte[4];
        f.Position = 0x3C;
        f.ReadExactly(b);
        int pe = BitConverter.ToInt32(b);
        if (pe > 0 && pe + 24 + 70 <= f.Length)
        {
            f.Position = pe;
            f.ReadExactly(b);
            if (b[0] == 'P' && b[1] == 'E') return pe + 24 + 68;   // same offset for PE32 and PE32+
        }
        throw new InvalidOperationException("caffeinate.exe is not a valid PE image");
    }
}

/// While any setting is journaled, a watcher (`caffeinate --repair --watch`) holds a handle to every
/// owning process and restores the setting the moment its owner exits, even if it was killed outright.
/// It is started through Task Scheduler rather than as a child, so "End process tree" on caffeinate
/// can't take it down too. The same task also fires at logon and every 5 minutes as a fallback.
internal static class RepairTask
{
    private const string Name = "repair";
    public const string WatcherMutex = @"Local\Caffeinate.Watcher";
    public const string ChangedEvent = @"Local\Caffeinate.JournalChanged";
    private static bool? _present;
    private static long _ranAt = long.MinValue;

    public static void Ensure()
    {
        try
        {
            if (_present != true)
            {
                // Re-register if missing or from an older version (which had no watcher). With no watcher running
                // it is almost certainly missing, so don't spend a process on asking; /create replaces it anyway.
                bool running = Mutex.TryOpenExisting(WatcherMutex, out var w);
                w?.Dispose();
                var (code, xml) = running ? Tasks.SchTasks("/query", "/tn", Tasks.Folder + Name, "/xml") : (1, "");
                if (code != 0 || !xml.Contains("--watch", StringComparison.Ordinal))
                    Tasks.Register(Name, Tasks.Xml("Restores power settings changed by caffeinate as soon as its process ends.",
                        [Tasks.LogonTrigger(), Tasks.RepeatingTrigger(TimeSpan.FromMinutes(5))], "--repair --watch", false,
                        instances: "IgnoreNew"));
                _present = true;
            }
            // Tell a running watcher about new owners, or start one.
            if (EventWaitHandle.TryOpenExisting(ChangedEvent, out var ev)) using (ev) ev.Set();
            if (Mutex.TryOpenExisting(WatcherMutex, out var m)) m.Dispose();
            else if (_ranAt == long.MinValue || Environment.TickCount64 - _ranAt > 5000)
            {
                // A watcher started moments ago may not be up yet; it reads the journal when it is.
                Tasks.SchTasks("/run", "/tn", Tasks.Folder + Name);
                _ranAt = Environment.TickCount64;
            }
        }
        catch (Exception e) { Log.Write($"could not start the repair watcher: {e.Message}"); }
    }

    public static void Remove()
    {
        if (_present == false) return;
        try { Tasks.Delete(Name); _present = false; _ranAt = long.MinValue; }
        catch (Exception e) { Log.Write($"could not remove repair task: {e.Message}"); }
    }
}
