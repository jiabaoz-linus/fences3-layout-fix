using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using DesktopDockUI;
using DesktopDockUI.Dialogs.Panes;
using DesktopDockUI.Simulation;

namespace FencesPrimary
{
    // Invoked by the existing Fences display-change command, before DeskGroupSettings.Save().
    internal static class PrimaryScreenLayout
    {
        private static readonly string LastPath = Path.Combine(Profiles.DirectoryPath, "last-embedded-layout.xml");
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

        private static void Store(string path, Layout layout)
        {
            if (layout != null && !layout.SameAs(Profiles.Read(path))) Profiles.Write(path, layout);
        }

        private static Screens PreviousScreen(string fingerprint, int dpi)
        {
            var monitors = ToolsPaneB.ParseResolutionFingerprint(fingerprint);
            if (monitors.Count(m => m.IsPrimary) != 1) return null;
            var previous = Screens.From(monitors.Select(m => new Display {
                Device = m.Name, Bounds = m.Bounds, Work = m.Bounds, Primary = m.IsPrimary, Dpi = dpi
            }).ToList());
            return previous.Matches(fingerprint) ? previous : null;
        }

        private static Layout Outgoing(Fences fences, string fingerprint, Layout last, Screens screen, out bool knownDpi)
        {
            knownDpi = false;
            if (String.IsNullOrEmpty(fingerprint)) return null;
            var previous = PreviousScreen(fingerprint, screen.Main.Dpi);
            if (previous == null || fences.Rows.Any(g => !g.On(previous))) return null;
            var outgoing = previous.Mode;
            knownDpi = last != null && last.Width == outgoing.Width && last.Height == outgoing.Height;
            if (knownDpi) outgoing.Dpi = last.Dpi;
            if (!knownDpi)
            {
                var directory = Path.GetDirectoryName(Profiles.PathFor(outgoing));
                if (Directory.Exists(directory))
                {
                    var candidates = Directory.GetFiles(directory, outgoing.Width + "x" + outgoing.Height + "-*dpi.xml");
                    if (candidates.Length == 1)
                    {
                        var existing = Profiles.Read(candidates[0]);
                        if (existing != null && existing.Width == outgoing.Width && existing.Height == outgoing.Height &&
                            existing.Groups.Count == fences.Rows.Count && existing.Groups.All(b =>
                                fences.Rows.Any(r => r.Box.Key == b.Key && r.Box.W == b.W)))
                        {
                            outgoing.Dpi = existing.Dpi;
                            knownDpi = true;
                        }
                    }
                }
            }
            outgoing.Groups = fences.Rows.Select(g => g.Box).ToList();
            if (!outgoing.Fits()) return null;
            // Reuse a known DPI when a single matching profile also corroborates the group widths.
            return outgoing;
        }

        private static bool WithinWork(Layout layout, Rectangle work)
        {
            return layout != null && layout.Fits() && layout.Groups.All(g => work.Contains(g.Rect)) &&
                !layout.Groups.Any(g => layout.Groups.Any(h => h != g && g.Rect.IntersectsWith(h.Rect)));
        }

        internal static Layout ReadGroups(IEnumerable<DeskGroup> groups, Screens screen, Fences fences)
        {
            var byId = fences.Rows.ToDictionary(r => Int32.Parse(r.Id));
            var result = screen.Mode;
            foreach (var group in groups)
            {
                Fence row;
                if (!byId.TryGetValue(group.ID, out row) ||
                    !String.Equals(group.szMonitor.Trim(), screen.Main.Device, StringComparison.OrdinalIgnoreCase) ||
                    group.MonitorX != screen.Origin.X || group.MonitorY != screen.Origin.Y ||
                    group.MonitorCX != result.Width || group.MonitorCY != result.Height) return null;
                result.Groups.Add(row.Box.At(new Rectangle(group.x - screen.Origin.X, group.y - screen.Origin.Y, group.cx, group.cy)));
                byId.Remove(group.ID);
            }
            return byId.Count == 0 && result.Fits() ? result : null;
        }

        private static Layout InitialBasis(Fences fences, Screens screen)
        {
            // On first use, retain monitor-local anchors and column widths even if some of
            // the original rectangles were saved on a monitor that has been disconnected.
            var basis = screen.Mode;
            foreach (var row in fences.Rows)
            {
                var b = row.Box;
                int w = Math.Max(1, Math.Min(b.W, basis.Width));
                int h = Math.Max(1, Math.Min(b.H, basis.Height));
                double x = b.X / (double)Math.Max(1, row.MW - b.W);
                double y = b.Y / (double)Math.Max(1, row.MH - b.H);
                var rect = new Rectangle((int)Math.Round(Math.Max(0, Math.Min(1, x)) * (basis.Width - w)),
                    (int)Math.Round(Math.Max(0, Math.Min(1, y)) * (basis.Height - h)), w, h);
                basis.Groups.Add(b.At(rect));
            }
            return basis;
        }

        internal static Layout Choose(Fences fences, Screens screen, IconRows grid, Layout basis,
            Layout saved, Layout native, bool sameMode, bool hasNativeCache)
        {
            // A repeat notification in the same mode must preserve manual drags. On re-entry
            // the saved profile belongs to this pixel size and DPI, even when the device changed.
            bool keepManual = sameMode && WithinWork(native, screen.Work);
            Layout preferred = keepManual ? native : saved;
            if (preferred == null && hasNativeCache && WithinWork(native, screen.Work) &&
                Arrange.UsableNative(native, basis, fences.SpacingX, fences.SpacingY)) preferred = native;
            var plan = fences.Desired(screen, basis, preferred);
            if (!keepManual) plan = Arrange.CenterVertically(plan, screen.Work);
            if (!WithinWork(plan, screen.Work)) plan = Arrange.Generate(plan, screen.Mode, screen.Work);
            return keepManual ? grid.Fit(plan, screen.Work) : grid.FitCentered(plan, screen.Work);
        }

        internal static bool Assign(IEnumerable<DeskGroup> groups, Screens screen, Fences fences, Layout plan)
        {
            if (!WithinWork(plan, screen.Work)) return false;
            var source = groups.ToList();
            var keys = fences.Rows.ToDictionary(r => Int32.Parse(r.Id), r => r.Box.Key);
            var boxes = plan.Groups.ToDictionary(b => b.Key);
            if (source.Count != boxes.Count || source.Select(g => g.ID).Distinct().Count() != source.Count ||
                source.Any(g => !keys.ContainsKey(g.ID) || !boxes.ContainsKey(keys[g.ID]))) return false;
            foreach (var g in source)
            {
                var b = boxes[keys[g.ID]];
                g.x = screen.Origin.X + b.X;
                g.y = screen.Origin.Y + b.Y;
                g.cx = b.W;
                g.cy = b.H;
                g.MonitorX = screen.Origin.X;
                g.MonitorY = screen.Origin.Y;
                g.MonitorCX = screen.Main.Bounds.Width;
                g.MonitorCY = screen.Main.Bounds.Height;
                g.szMonitor = screen.Main.Device;
            }
            return true;
        }

        internal static bool Fit(DeskGroupSettings state, string previous, string fingerprint)
        {
            if (!Settings.StoreGroupDataPerResolution || !Settings.AdjustGroupsForResolution_FollowPrimary) return false;
            IntPtr previousContext = IntPtr.Zero;
            try
            {
                previousContext = SetThreadDpiAwarenessContext(new IntPtr(-4));
                var screen = Screens.Current();
                if (!screen.Matches(fingerprint)) return false;
                var fences = Fences.Read();
                if (!screen.Matches(fences.Fingerprint)) return false;
                var last = Profiles.Read(LastPath);
                var native = ReadGroups(state.Groups, screen, fences);
                bool repeated = previous == fingerprint;
                bool sameMode = repeated && last != null && last.Mode == screen.Mode.Mode;
                bool knownOutgoingDpi = false;
                var outgoing = repeated ? null : Outgoing(fences, previous, last, screen, out knownOutgoingDpi);
                var seed = Profiles.Read(Profiles.SeedPath);
                var basis = seed ?? outgoing ?? native ?? InitialBasis(fences, screen);
                var savedPath = Profiles.PathFor(screen.Mode);
                var saved = knownOutgoingDpi && outgoing != null && outgoing.Mode == screen.Mode.Mode
                    ? outgoing : Profiles.Read(savedPath);
                var cache = Settings.ResolutionSetting_Get("Resolution" + fingerprint);
                bool cacheApplies = cache != null && cache.Length == 10 * fences.Rows.Count &&
                    !(repeated && last != null && last.Mode != screen.Mode.Mode);
                var plan = Choose(fences, screen, IconRows.Read(fences), basis, saved, native, sameMode, cacheApplies);
                if (screen.Stamp != Screens.Current().Stamp || !Assign(state.Groups, screen, fences, plan)) return false;
                // Optional profile I/O must not suppress the native Save after assigning the group rectangles.
                try
                {
                    if (knownOutgoingDpi && outgoing != null && outgoing.Mode != plan.Mode)
                        Store(Profiles.PathFor(outgoing), outgoing);
                    if (seed == null) Store(Profiles.SeedPath, basis);
                    Store(savedPath, plan);
                    Store(LastPath, plan);
                }
                catch (Exception ex) { Trace.WriteLine("Fences primary layout profile: " + ex.Message); }
                return !plan.SameAs(native);
            }
            catch (Exception ex) { Trace.WriteLine("Fences primary layout: " + ex.Message); return false; }
            finally { if (previousContext != IntPtr.Zero) SetThreadDpiAwarenessContext(previousContext); }
        }

        internal static void RefreshCurrent(string previous, string fingerprint)
        {
            if (!Settings.StoreGroupDataPerResolution || !Settings.AdjustGroupsForResolution_FollowPrimary) return;
            var state = new DeskGroupSettings();
            if (!Fit(state, previous, fingerprint)) return;
            state.Save();
            Settings.UpdateDesktop_FullReload();
        }
    }
}
