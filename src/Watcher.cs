using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FencesPrimary
{
    internal sealed class Watcher : IDisposable
    {
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1250 };
        private readonly EventWaitHandle stop;
        private string topology;
        private Layout preferred, candidate;
        private DateTime changedAt, guardUntil, nextDetect, retryAt;
        private IconRows grid;
        private DateTime nextIconRead;
        private int displayEvent = 1;
        private string lastError;

        internal Watcher(EventWaitHandle stopEvent)
        {
            stop = stopEvent;
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            SystemEvents.PowerModeChanged += PowerChanged;
            SystemEvents.SessionSwitch += SessionChanged;
            timer.Tick += Tick;
            timer.Start();
        }

        private void DisplayChanged(object sender, EventArgs e) { Interlocked.Exchange(ref displayEvent, 1); }
        private void PowerChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) DisplayChanged(sender, e);
        }
        private void SessionChanged(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.RemoteConnect ||
                e.Reason == SessionSwitchReason.ConsoleConnect) DisplayChanged(sender, e);
        }

        private void Tick(object sender, EventArgs e)
        {
            if (stop.WaitOne(0)) { Application.ExitThread(); return; }
            try
            {
                var now = DateTime.UtcNow;
                if (now < retryAt && Interlocked.CompareExchange(ref displayEvent, 0, 0) == 0) return;
                Step(now);
                lastError = null;
            }
            catch (Exception ex)
            {
                if (lastError != ex.Message) App.Log("Waiting: " + ex.Message);
                lastError = ex.Message;
                retryAt = DateTime.UtcNow.AddSeconds(4);
            }
        }

        private void Step(DateTime now)
        {
            var screen = Screens.Current();
            if (Interlocked.Exchange(ref displayEvent, 0) != 0 || topology != screen.Stamp)
            {
                topology = screen.Stamp;
                changedAt = now;
                nextDetect = now.AddSeconds(8);
                preferred = null;
                candidate = null;
                grid = null;
            }
            if (now < changedAt.AddSeconds(2) || (Screens.GetAsyncKeyState(1) & 0x8000) != 0) return;
            var fences = Fences.Read();
            if (!screen.Matches(fences.Fingerprint))
            {
                if (now >= nextDetect)
                {
                    nextDetect = now.AddSeconds(30);
                    Fences.Invoke("/changedresolutions");
                }
                return;
            }
            string path = Profiles.PathFor(screen.Mode);
            var live = fences.Capture(screen);
            // Group rectangles are cheap to poll. Read the icon table less frequently, and
            // immediately on entry to a new screen mode or change of the native icon pitch.
            if (grid == null || now >= nextIconRead || !grid.SamePitch(fences))
            {
                grid = IconRows.Read(fences);
                nextIconRead = now.AddSeconds(8);
            }
            if (preferred == null)
            {
                var saved = Profiles.Read(path);
                var seed = Profiles.Read(Profiles.SeedPath);
                if (seed == null) throw new InvalidDataException("The original primary layout is missing.");
                var basis = Profiles.Read(Profiles.PathFor(seed)) ?? seed;
                var source = saved;
                // Native records have no DPI. Only borrow one when there is no competing
                // scale-specific profile for this resolution, and the icon columns still fit.
                string directory = Path.GetDirectoryName(path);
                if (source == null && (!Directory.Exists(directory) ||
                    !Directory.EnumerateFiles(directory, screen.Mode.Width + "x" + screen.Mode.Height + "-*dpi.xml").Any()))
                {
                    var native = fences.ReadNative(screen);
                    if (Arrange.UsableNative(native, basis, fences.SpacingX, fences.SpacingY)) source = native;
                }
                var plan = grid.FitCentered(fences.Desired(screen, basis, source), screen.Work);
                bool moved = fences.Apply(screen, plan);
                if (!plan.SameAs(saved)) Profiles.Write(path, plan);
                preferred = plan;
                guardUntil = DateTime.UtcNow.AddSeconds(6);
                App.Log((saved == null ? "Created " : "Selected ") + plan.Mode + " on " + screen.Main.Device +
                    ", " + plan.Groups.Count + " groups; " + (moved ? "reloaded" : "already positioned"));
                return;
            }
            if (preferred.SameAs(live))
            {
                candidate = null;
                var adjusted = grid.Fit(preferred, screen.Work);
                if (!adjusted.SameAs(preferred)) Save(screen, fences, grid.FitCentered(adjusted, screen.Work), "Aligned icon rows");
                return;
            }

            // Let Fences finish its own asynchronous display-change writes. Never save an outgoing
            // or half-restored geometry over the incoming screen's preferred profile.
            if (now < guardUntil || live == null)
            {
                var desired = grid.FitCentered(fences.Desired(screen, preferred, preferred), screen.Work);
                Save(screen, fences, desired, "Restored");
                candidate = null;
                return;
            }
            // Two identical stable observations after mouse-up constitute a manual layout edit.
            if (!live.SameAs(candidate)) { candidate = live; return; }
            if (Screens.Current().Stamp != topology || Interlocked.CompareExchange(ref displayEvent, 0, 0) != 0) return;
            grid = IconRows.Read(fences);
            nextIconRead = now.AddSeconds(8);
            Save(screen, fences, grid.Fit(live, screen.Work), "Saved edited");
            candidate = null;
        }

        private void Save(Screens screen, Fences fences, Layout plan, string operation)
        {
            bool moved = fences.Apply(screen, plan);
            if (!plan.SameAs(preferred)) Profiles.Write(Profiles.PathFor(plan), plan);
            preferred = plan;
            if (moved) guardUntil = DateTime.UtcNow.AddSeconds(6);
            App.Log(operation + " " + plan.Mode + " on " + screen.Main.Device);
        }

        public void Dispose()
        {
            timer.Stop();
            timer.Dispose();
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            SystemEvents.PowerModeChanged -= PowerChanged;
            SystemEvents.SessionSwitch -= SessionChanged;
        }
    }

    internal static class App
    {
        private const string StopName = @"Local\FencesPrimaryLayouts.Stop";
        private const string MutexName = @"Local\FencesPrimaryLayouts.Watcher";

        internal static void Log(string message)
        {
            try
            {
                string path = Path.Combine(Profiles.DirectoryPath, "layout.log");
                Directory.CreateDirectory(Profiles.DirectoryPath);
                if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024)
                {
                    if (File.Exists(path + ".previous")) File.Replace(path, path + ".previous", null);
                    else File.Move(path, path + ".previous");
                }
                File.AppendAllText(path, DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz") + " " + message + Environment.NewLine);
            }
            catch (IOException) { /* Logging is optional and never blocks the layout change. */ }
            catch (UnauthorizedAccessException) { }
        }

        [STAThread]
        internal static int Main(string[] args)
        {
            try
            {
                string action = args.Length == 0 ? "--watch" : args[0];
                if (args.Length > 1 && (args.Length != 2 || action != "--init")) throw new ArgumentException("Unexpected arguments.");
                if (action == "--stop")
                {
                    EventWaitHandle handle;
                    if (EventWaitHandle.TryOpenExisting(StopName, out handle)) using (handle) { handle.Set(); }
                    return 0;
                }
                if (Fences.ProgramPath == null || FileVersionInfo.GetVersionInfo(Fences.ProgramPath).FileMajorPart != 3)
                    throw new InvalidOperationException("Fences 3 is required.");
                if (action == "--init" || action == "--inspect" || action == "--preview-rows")
                {
                    var screen = Screens.Current();
                    var fences = Fences.Read();
                    var live = fences.Capture(screen);
                    if (action == "--preview-rows")
                    {
                        if (live == null) throw new IOException("Waiting for an active primary layout.");
                        var grid = IconRows.Read(fences);
                        var plan = grid.Fit(live, screen.Work);
                        Console.WriteLine("Mode={0} Grid={1}x{2} Work={3} Aligned={4}", live.Mode,
                            fences.SpacingX, fences.SpacingY, screen.Work, plan.SameAs(live));
                        foreach (var b in live.Groups)
                        {
                            var to = plan.Groups.Single(g => g.Key == b.Key);
                            Console.WriteLine("{0}: {1} -> {2}; {3}", b.Name, b.Rect, to.Rect, grid.Measure(b));
                        }
                        return 0;
                    }
                    if (action == "--init")
                    {
                        var seed = Profiles.Read(Profiles.SeedPath);
                        if (seed == null)
                        {
                            seed = args.Length == 2 ? Profiles.Read(args[1]) : live;
                            if (seed == null || !seed.Groups.Select(b => b.Key).OrderBy(k => k)
                                .SequenceEqual(fences.Rows.Select(g => g.Box.Key).OrderBy(k => k)))
                                throw new IOException("Choose a known primary layout with the current Fence group identifiers.");
                            Profiles.Write(Profiles.SeedPath, seed);
                        }
                        if (Profiles.Read(Profiles.PathFor(seed)) == null) Profiles.Write(Profiles.PathFor(seed), seed);
                        if (Arrange.UsableNative(live, seed, fences.SpacingX, fences.SpacingY) && Profiles.Read(Profiles.PathFor(live)) == null)
                            Profiles.Write(Profiles.PathFor(live), live);
                        Log("Initialized from " + seed.Mode + ", " + seed.Groups.Count + " groups");
                    }
                    Console.WriteLine("Primary={0} Mode={1} Work={2} AllOnPrimary={3} SavedMatchesLive={4}",
                        screen.Main.Device, screen.Mode.Mode, screen.Work, live != null,
                        live != null && live.SameAs(Profiles.Read(Profiles.PathFor(screen.Mode))));
                    foreach (var g in fences.Rows) Console.WriteLine("{0}: {1} ({2},{3}) {4}x{5}", g.Box.Name, g.Device, g.Box.X, g.Box.Y, g.Box.W, g.Box.H);
                    return 0;
                }
                if (action != "--watch") throw new ArgumentException("Unknown action " + action);
                bool created;
                using (var mutex = new Mutex(true, MutexName, out created))
                {
                    if (!created) return 0;
                    using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName))
                    using (var watcher = new Watcher(stop))
                    {
                        Log("Watcher started");
                        Application.Run();
                        Log("Watcher stopped");
                    }
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                if (args.Length == 0 || (args[0] != "--inspect" && args[0] != "--preview-rows")) Log("Error: " + ex.Message);
                return 1;
            }
        }
    }
}
