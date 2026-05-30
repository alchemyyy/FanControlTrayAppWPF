using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Management;
using System.Windows.Threading;

namespace FanControlTrayAppWPF.Services;

// One running process the service has seen. Mirrors what Windows Task Manager shows for a row:
// PID, ImageName, and CommandLine. CommandLine may be empty if WMI is unavailable or if the
// querying process lacks privilege to read it for another user's session.
public sealed class ProcessSnapshot
{
    public int Pid { get; init; }
    public string ImageName { get; init; } = string.Empty;
    public string CommandLine { get; init; } = string.Empty;
    public DateTime FirstSeenUtc { get; init; }
}

// First-pass skeleton service that maintains a live view of running processes. Two mechanisms
// run side by side:
//   1. WMI subscriptions to __InstanceCreationEvent and __InstanceDeletionEvent on Win32_Process
//      for low-latency add/remove notifications.
//   2. A periodic reconciliation sweep (ProcessListPollIntervalMs) that catches missed events
//      and acts as the primary mechanism if WMI is unavailable.
//
// What this pass does NOT do yet:
//   * Per-process resource readings (CPU/RAM)
//   * Match-rule evaluation for triggers
//   * Persistence of process-matched fan profiles
public sealed class ProcessRunningService : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<int, ProcessSnapshot> _processes = [];
    private readonly ObservableCollection<ProcessSnapshot> _observable = [];

    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private ManagementEventWatcher? _createWatcher;
    private ManagementEventWatcher? _deleteWatcher;
    private bool _disposed;

    public ReadOnlyObservableCollection<ProcessSnapshot> Processes { get; }

    public event Action<ProcessSnapshot>? ProcessStarted;
    public event Action<ProcessSnapshot>? ProcessExited;

    public ProcessRunningService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        Processes = new ReadOnlyObservableCollection<ProcessSnapshot>(_observable);
    }

    public void Start()
    {
        if (_pollCts != null) return;

        InitialSnapshot();
        TryStartWmiSubscriptions();

        _pollCts = new CancellationTokenSource();
        _pollTask = Task.Run(() => PollLoop(_pollCts.Token));
    }

    public void Stop()
    {
        if (_pollCts != null)
        {
            _pollCts.Cancel();
            try { _pollTask?.Wait(2000); }
            catch (AggregateException) { /* poll loop already exited */ }
            _pollCts.Dispose();
            _pollCts = null;
            _pollTask = null;
        }

        StopWmiWatcher(ref _createWatcher);
        StopWmiWatcher(ref _deleteWatcher);
    }

    // Cold-start sweep using Process.GetProcesses. We hit WMI once afterwards for command lines.
    private void InitialSnapshot()
    {
        Dictionary<int, (string image, string cmdLine)> wmiCmdLines = QueryCommandLines();
        DateTime now = DateTime.UtcNow;
        foreach (Process p in Process.GetProcesses())
        {
            string image = SafeProcessName(p);
            string cmd = wmiCmdLines.TryGetValue(p.Id, out (string image, string cmdLine) entry)
                ? entry.cmdLine : string.Empty;
            ProcessSnapshot snap = new()
            {
                Pid = p.Id,
                ImageName = image,
                CommandLine = cmd,
                FirstSeenUtc = now,
            };
            if (_processes.TryAdd(p.Id, snap)) _observable.Add(snap);
            p.Dispose();
        }
    }

    private void TryStartWmiSubscriptions()
    {
        try
        {
            // WITHIN 1 = poll every 1 second on the WMI side; for higher cadence raise the floor.
            _createWatcher = new ManagementEventWatcher(new WqlEventQuery(
                "SELECT * FROM __InstanceCreationEvent WITHIN 1 WHERE TargetInstance ISA 'Win32_Process'"));
            _createWatcher.EventArrived += OnWmiCreate;
            _createWatcher.Start();

            _deleteWatcher = new ManagementEventWatcher(new WqlEventQuery(
                "SELECT * FROM __InstanceDeletionEvent WITHIN 1 WHERE TargetInstance ISA 'Win32_Process'"));
            _deleteWatcher.EventArrived += OnWmiDelete;
            _deleteWatcher.Start();
        }
        catch (Exception ex)
        {
            // WMI not available (rare on modern Windows but possible on locked-down SKUs).
            // The polling fallback still keeps the snapshot fresh.
            WPFLog.Log($"ProcessRunningService: WMI subscription failed, falling back to polling. {ex.Message}");
            StopWmiWatcher(ref _createWatcher);
            StopWmiWatcher(ref _deleteWatcher);
        }
    }

    private void OnWmiCreate(object sender, EventArrivedEventArgs e)
    {
        try
        {
            using ManagementBaseObject target = (ManagementBaseObject)e.NewEvent["TargetInstance"];
            int pid = Convert.ToInt32(target["ProcessId"]);
            string image = target["Name"] as string ?? string.Empty;
            string cmd = target["CommandLine"] as string ?? string.Empty;

            _dispatcher.BeginInvoke(() =>
            {
                if (_processes.ContainsKey(pid)) return;
                ProcessSnapshot snap = new()
                {
                    Pid = pid,
                    ImageName = image,
                    CommandLine = cmd,
                    FirstSeenUtc = DateTime.UtcNow,
                };
                _processes[pid] = snap;
                _observable.Add(snap);
                ProcessStarted?.Invoke(snap);
            });
        }
        catch (Exception ex) { WPFLog.Log($"ProcessRunningService: create event handler error: {ex.Message}"); }
    }

    private void OnWmiDelete(object sender, EventArrivedEventArgs e)
    {
        try
        {
            using ManagementBaseObject target = (ManagementBaseObject)e.NewEvent["TargetInstance"];
            int pid = Convert.ToInt32(target["ProcessId"]);
            _dispatcher.BeginInvoke(() => RemovePid(pid));
        }
        catch (Exception ex) { WPFLog.Log($"ProcessRunningService: delete event handler error: {ex.Message}"); }
    }

    // Reconciliation sweep: catch any creates/deletes WMI dropped, and refresh command lines for
    // processes that started before we managed to query them. Process.GetProcesses enumerates
    // every running PID on Windows and can take tens of ms; it runs on this background loop so
    // the UI thread stays free for slider drags and frame paints. Snapshot mutations marshal
    // back to the dispatcher because the ObservableCollection is bound to UI.
    private async Task PollLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                HashSet<int> currentPids = new(
                    Process.GetProcesses().Select(p => { int id = p.Id; p.Dispose(); return id; }));

                List<ProcessSnapshot> newcomers = [];
                foreach (int pid in currentPids)
                {
                    if (_processes.ContainsKey(pid)) continue;
                    try
                    {
                        using Process p = Process.GetProcessById(pid);
                        newcomers.Add(new ProcessSnapshot
                        {
                            Pid = pid,
                            ImageName = SafeProcessName(p),
                            CommandLine = string.Empty,
                            FirstSeenUtc = DateTime.UtcNow,
                        });
                    }
                    catch { /* exited between enumeration and lookup */ }
                }

                await _dispatcher.InvokeAsync(() =>
                {
                    foreach (int gone in _processes.Keys.Where(id => !currentPids.Contains(id)).ToList())
                        RemovePid(gone);

                    foreach (ProcessSnapshot snap in newcomers)
                    {
                        if (_processes.ContainsKey(snap.Pid)) continue;
                        _processes[snap.Pid] = snap;
                        _observable.Add(snap);
                        ProcessStarted?.Invoke(snap);
                    }
                }, DispatcherPriority.Background);
            }
            catch (Exception ex) { WPFLog.Log($"ProcessRunningService poll failed: {ex.Message}"); }

            try { await Task.Delay(TimeConstants.ProcessListPollIntervalMs, token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void RemovePid(int pid)
    {
        if (!_processes.TryGetValue(pid, out ProcessSnapshot? snap)) return;
        _processes.Remove(pid);
        _observable.Remove(snap);
        ProcessExited?.Invoke(snap);
    }

    // One-shot WMI query for command lines. Returns a dict keyed by PID. Used during the cold-
    // start snapshot and by future on-demand refreshes for processes whose command line wasn't
    // captured at create time.
    private static Dictionary<int, (string image, string cmdLine)> QueryCommandLines()
    {
        Dictionary<int, (string image, string cmdLine)> result = [];
        try
        {
            using ManagementObjectSearcher searcher =
                new("SELECT ProcessId, Name, CommandLine FROM Win32_Process");
            using ManagementObjectCollection rows = searcher.Get();
            foreach (ManagementBaseObject row in rows)
            {
                int pid = Convert.ToInt32(row["ProcessId"]);
                string image = row["Name"] as string ?? string.Empty;
                string cmd = row["CommandLine"] as string ?? string.Empty;
                result[pid] = (image, cmd);
                row.Dispose();
            }
        }
        catch (Exception ex)
        {
            WPFLog.Log($"ProcessRunningService: WMI command-line query failed: {ex.Message}");
        }
        return result;
    }

    private static string SafeProcessName(Process p)
    {
        try { return p.ProcessName + ".exe"; }
        catch { return string.Empty; }
    }

    private static void StopWmiWatcher(ref ManagementEventWatcher? watcher)
    {
        if (watcher == null) return;
        try { watcher.Stop(); } catch { /* ignore */ }
        try { watcher.Dispose(); } catch { /* ignore */ }
        watcher = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
