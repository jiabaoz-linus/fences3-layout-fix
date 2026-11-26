using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace FencesPrimary
{
    internal class Display
    {
        internal string Device;
        internal Rectangle Bounds, Work;
        internal bool Primary;
        internal int Dpi;
        internal string NativePart()
        {
            return String.Join("|", Bounds.X, Bounds.Y, Bounds.Width, Bounds.Height, Primary ? 1 : 0, Device);
        }
    }

    internal class Screens
    {
        internal Display Main;
        internal Point Origin;
        internal string NativeKey, Stamp;
        internal Rectangle Work;
        internal Layout Mode { get { return new Layout { Width = Main.Bounds.Width, Height = Main.Bounds.Height, Dpi = Main.Dpi }; } }
        private static readonly Regex Record = new Regex(@"\[(-?\d+\|-?\d+\|\d+\|\d+\|[01]\|[^\]|]+)\];",
            RegexOptions.CultureInvariant);
        internal static string Ordered(IEnumerable<string> parts)
        {
            return String.Join(";", parts.OrderBy(s => s, StringComparer.OrdinalIgnoreCase)).ToUpperInvariant();
        }

        internal bool Matches(string native)
        {
            if (String.IsNullOrEmpty(native)) return false;
            var records = Record.Matches(native).Cast<Match>().ToArray();
            return records.Sum(m => m.Length) == native.Length && Ordered(records.Select(m => m.Groups[1].Value)) == NativeKey;
        }

        internal static Screens From(List<Display> displays)
        {
            var primary = displays.Single(d => d.Primary);
            var work = primary.Work;
            work.Offset(-primary.Bounds.X, -primary.Bounds.Y);
            return new Screens {
                Main = primary, Work = work,
                // Fences uses pixels measured from the top-left of the virtual desktop.
                Origin = new Point(primary.Bounds.X - displays.Min(d => d.Bounds.X), primary.Bounds.Y - displays.Min(d => d.Bounds.Y)),
                NativeKey = Ordered(displays.Select(d => d.NativePart())),
                Stamp = Ordered(displays.Select(d => d.NativePart() + "|" + d.Dpi + "|" + d.Work))
            };
        }

        [StructLayout(LayoutKind.Sequential)] private struct Rect
        {
            public int L, T, R, B;
            public Rectangle Value { get { return Rectangle.FromLTRB(L, T, R, B); } }
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct MonitorInfo
        {
            public int Size;
            public Rect Bounds, Work;
            public int Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        }
        private delegate bool MonitorProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);
        [DllImport("user32")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorProc proc, IntPtr arg);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("shcore")] private static extern int GetDpiForMonitor(IntPtr monitor, int mode, out uint x, out uint y);
        [DllImport("user32")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32")] internal static extern short GetAsyncKeyState(int key);

        internal static Screens Current()
        {
            SetThreadDpiAwarenessContext(new IntPtr(-4));
            var displays = new List<Display>();
            bool ok = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr m, IntPtr h, IntPtr r, IntPtr d) {
                var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
                uint dx, dy;
                if (!GetMonitorInfo(m, ref info) || GetDpiForMonitor(m, 0, out dx, out dy) != 0 || dx == 0) return false;
                displays.Add(new Display { Bounds = info.Bounds.Value, Work = info.Work.Value,
                    Primary = (info.Flags & 1) != 0, Device = info.Device, Dpi = (int)dx });
                return true;
            }, IntPtr.Zero);
            if (!ok || displays.Count == 0 || displays.Any(d => d.Work.Width <= 0 || d.Work.Height <= 0))
                throw new IOException("Windows is changing the monitor configuration.");
            return From(displays);
        }
    }

    internal class Fence
    {
        internal string Slot, Raw, Id, Device;
        internal string[] Fields;
        internal int MX, MY, MW, MH;
        internal Box Box;

        internal Fence(string slot, string raw)
        {
            Slot = slot; Raw = raw; Fields = raw.Split('|');
            if (Fields.Length < 12) throw new InvalidDataException("Incomplete Fence record in Groups/" + slot);
            Id = Fields[0];
            int.Parse(Id, CultureInfo.InvariantCulture);
            Device = Clean(Fields[7]);
            MX = Int(8); MY = Int(9); MW = Int(10); MH = Int(11);
            Guid guid;
            string key = Fields.Length > 22 && Guid.TryParse(Fields[22].Trim(), out guid) ? guid.ToString("D") : "id-" + Id;
            Box = new Box { Key = key, Name = Clean(Fields[6]), X = Int(1) - MX, Y = Int(2) - MY, W = Int(3), H = Int(4) };
        }

        private int Int(int index) { return int.Parse(Fields[index], CultureInfo.InvariantCulture); }
        private static string Clean(string s) { return s.TrimEnd(' ', (char)96, '\0'); }
        internal bool On(Screens s)
        {
            return String.Equals(Device, s.Main.Device, StringComparison.OrdinalIgnoreCase) &&
                MX == s.Origin.X && MY == s.Origin.Y && MW == s.Main.Bounds.Width && MH == s.Main.Bounds.Height;
        }

        internal string[] Native(Box b, Screens s)
        {
            return new[] { Id, (s.Origin.X + b.X).ToString(), (s.Origin.Y + b.Y).ToString(), b.W.ToString(), b.H.ToString(),
                s.Origin.X.ToString(), s.Origin.Y.ToString(), s.Main.Bounds.Width.ToString(), s.Main.Bounds.Height.ToString(), s.Main.Device };
        }
        internal string WithGeometry(string[] r)
        {
            var fields = (string[])Fields.Clone();
            Array.Copy(r, 1, fields, 1, 4);
            fields[7] = r[9] + Fields[7].Substring(Device.Length);
            Array.Copy(r, 5, fields, 8, 4);
            return String.Join("|", fields);
        }
    }

    internal class Fences
    {
        internal const string Root = @"Software\Stardock\Fences\";
        internal string Fingerprint;
        internal List<Fence> Rows;
        internal int SpacingX, SpacingY;
        internal static readonly string ProgramPath = new[] {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        }.Select(dir => Path.Combine(dir, @"Stardock\Fences\Fences.exe")).FirstOrDefault(File.Exists);

        internal static Fences Read()
        {
            using (var settings = Registry.CurrentUser.OpenSubKey(Root + "Settings"))
            using (var groups = Registry.CurrentUser.OpenSubKey(Root + "Groups"))
            {
                if (settings == null || groups == null) throw new IOException("Fences 3 registry settings are unavailable.");
                var rows = new List<Fence>();
                foreach (var name in groups.GetValueNames().Where(n => Regex.IsMatch(n, @"^\d+$")).OrderBy(Int32.Parse))
                    rows.Add(new Fence(name, (string)groups.GetValue(name)));
                if (rows.Count == 0 || rows.Count != Convert.ToInt32(groups.GetValue("", rows.Count)) ||
                    rows.Select(g => g.Id).Distinct().Count() != rows.Count ||
                    rows.Select(g => g.Box.Key).Distinct().Count() != rows.Count)
                    throw new IOException("Fences is updating the list of groups.");
                return new Fences { Fingerprint = settings.GetValue("ResolutionLast") as string, Rows = rows,
                    SpacingX = Math.Max(1, Convert.ToInt32(settings.GetValue("LastIconSpacingX", 1))),
                    SpacingY = Math.Max(1, Convert.ToInt32(settings.GetValue("LastIconSpacingY", 1))) };
            }
        }

        internal Layout Capture(Screens screen)
        {
            var layout = screen.Mode;
            if (!screen.Matches(Fingerprint) || Rows.Any(g => !g.On(screen))) return null;
            layout.Groups = Rows.Select(g => g.Box).ToList();
            return layout.Fits() ? layout : null;
        }

        internal Layout DecodeNative(string[] data, Screens screen)
        {
            if (data == null || data.Length != Rows.Count * 10) return null;
            var rows = Rows.ToDictionary(g => g.Id);
            var result = screen.Mode;
            for (int i = 0; i < data.Length; i += 10)
            {
                Fence row;
                if (!rows.TryGetValue(data[i], out row)) return null;
                rows.Remove(data[i]);
                var n = new int[8];
                for (int j = 0; j < n.Length; j++) if (!Int32.TryParse(data[i + j + 1], out n[j])) return null;
                if (n[4] != screen.Origin.X || n[5] != screen.Origin.Y || n[6] != result.Width || n[7] != result.Height ||
                    !String.Equals(data[i + 9], screen.Main.Device, StringComparison.OrdinalIgnoreCase)) return null;
                result.Groups.Add(row.Box.At(new Rectangle(n[0] - n[4], n[1] - n[5], n[2], n[3])));
            }
            return result.Fits() ? result : null;
        }

        internal Layout ReadNative(Screens screen)
        {
            using (var settings = Registry.CurrentUser.OpenSubKey(Root + "Settings"))
                return settings == null ? null : DecodeNative(settings.GetValue("Resolution" + Fingerprint) as string[], screen);
        }

        internal string Describe(Screens s)
        {
            return "Windows [" + s.NativeKey + "] " + s.Mode.Mode + "; Fences " + Fingerprint + "; groups " +
                String.Join(", ", Rows.Select(g => g.Box.Name + "=" + g.Device + "@" + g.MX + "," + g.MY +
                    "/" + g.MW + "x" + g.MH + ":" + g.Box.Rect));
        }

        internal Layout Desired(Screens s, Layout seed, Layout saved)
        {
            if (saved != null && saved.Mode != s.Mode.Mode) throw new InvalidDataException("Saved mode does not match the primary screen.");
            var existing = Rows.ToDictionary(g => g.Box.Key);
            var basis = new Layout { Width = seed.Width, Height = seed.Height, Dpi = seed.Dpi };
            basis.Groups.AddRange(seed.Groups.Where(b => existing.ContainsKey(b.Key)));
            foreach (var row in Rows.Where(g => !basis.Groups.Any(b => b.Key == g.Box.Key)))
            {
                var b = row.Box;
                double scale = seed.Dpi / (double)s.Main.Dpi;
                int w = Math.Max(1, Math.Min(seed.Width, (int)Math.Round(Math.Max(1, b.W) * scale)));
                int h = Math.Max(1, Math.Min(seed.Height, (int)Math.Round(Math.Max(1, b.H) * scale)));
                int x = Math.Max(0, Math.Min(seed.Width - w, (int)(b.X * (double)seed.Width / Math.Max(1, row.MW))));
                int y = Math.Max(0, Math.Min(seed.Height - h, (int)(b.Y * (double)seed.Height / Math.Max(1, row.MH))));
                basis.Groups.Add(b.At(new Rectangle(x, y, w, h)));
            }
            if (saved == null) return Arrange.Generate(basis, s.Mode, s.Work);
            var desired = s.Mode;
            desired.Groups.AddRange(saved.Groups.Where(b => existing.ContainsKey(b.Key)));
            foreach (var row in Rows.Where(g => !desired.Groups.Any(b => b.Key == g.Box.Key)))
            {
                if (!Arrange.AddInFreeSpace(desired, row.Box, s.Work))
                {
                    desired.Groups.AddRange(Rows.Where(g => !desired.Groups.Any(b => b.Key == g.Box.Key)).Select(g => g.Box).ToList());
                    return Arrange.Generate(desired, s.Mode, s.Work);
                }
            }
            return desired;
        }

        internal static void Invoke(string argument)
        {
            if (ProgramPath == null || FileVersionInfo.GetVersionInfo(ProgramPath).FileMajorPart != 3)
                throw new IOException("The installed Fences 3 executable is unavailable.");
            using (var p = Process.Start(new ProcessStartInfo(ProgramPath, argument) {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden }))
            {
                if (!p.WaitForExit(8000) || p.ExitCode != 0) throw new IOException("Fences did not finish " + argument);
            }
        }

        // Only the rectangle/monitor fields and this one native resolution cache belong to this change.
        internal bool Apply(Screens s, Layout desired, bool trackReload = true)
        {
            if (!desired.Fits() || !s.Matches(Fingerprint)) throw new IOException("Waiting for a stable primary display.");
            var boxes = desired.Groups.ToDictionary(b => b.Key);
            var chunks = Rows.Select(g => g.Native(boxes[g.Box.Key], s)).ToArray();
            var newRaw = Rows.Select((g, i) => g.WithGeometry(chunks[i])).ToArray();
            var cache = chunks.SelectMany(r => r).ToArray();
            string name = "Resolution" + Fingerprint;
            string pending = Path.Combine(Profiles.DirectoryPath, "reload-pending");
            bool moved = false, cacheWritten = false;
            var touched = new List<int>();
            const System.Security.AccessControl.RegistryRights values =
                System.Security.AccessControl.RegistryRights.QueryValues | System.Security.AccessControl.RegistryRights.SetValue;
            using (var groups = Registry.CurrentUser.OpenSubKey(Root + "Groups", RegistryKeyPermissionCheck.ReadWriteSubTree, values))
            using (var settings = Registry.CurrentUser.OpenSubKey(Root + "Settings", RegistryKeyPermissionCheck.ReadWriteSubTree, values))
            {
                if (groups == null || settings == null || (string)settings.GetValue("ResolutionLast") != Fingerprint ||
                    Screens.Current().Stamp != s.Stamp || Rows.Any(g => (string)groups.GetValue(g.Slot) != g.Raw) ||
                    groups.GetValueNames().Count(n => Regex.IsMatch(n, @"^\d+$")) != Rows.Count)
                    throw new IOException("Display or groups changed during layout selection.");
                object previous = settings.GetValue(name);
                var oldCache = previous as string[];
                if (previous != null && oldCache == null) throw new InvalidDataException("Unexpected resolution record type.");
                try
                {
                    moved = Rows.Where((g, i) => g.Raw != newRaw[i]).Any();
                    if (moved && trackReload) File.WriteAllText(pending, desired.Mode);
                    if (oldCache == null || !cache.SequenceEqual(oldCache))
                    {
                        settings.SetValue(name, cache, RegistryValueKind.MultiString);
                        cacheWritten = true;
                    }
                    for (int i = 0; i < Rows.Count; i++)
                    {
                        var row = Rows[i];
                        if (row.Raw == newRaw[i]) continue;
                        if ((string)settings.GetValue("ResolutionLast") != Fingerprint || (string)groups.GetValue(row.Slot) != row.Raw)
                            throw new IOException("Fences changed a group during restore.");
                        groups.SetValue(row.Slot, newRaw[i], RegistryValueKind.String);
                        touched.Add(i);
                    }
                    if (Screens.Current().Stamp != s.Stamp) throw new IOException("Monitor changed during restore.");
                    if (moved || (trackReload && File.Exists(pending)))
                    {
                        Invoke("/reloadpreferencesandlayout");
                        if (trackReload) File.Delete(pending);
                    }
                }
                catch
                {
                    foreach (int i in touched)
                        if ((string)groups.GetValue(Rows[i].Slot) == newRaw[i]) groups.SetValue(Rows[i].Slot, Rows[i].Raw, RegistryValueKind.String);
                    var current = settings.GetValue(name) as string[];
                    if (cacheWritten && current != null && current.SequenceEqual(cache))
                    {
                        if (oldCache == null) settings.DeleteValue(name, false);
                        else settings.SetValue(name, oldCache, RegistryValueKind.MultiString);
                    }
                    throw;
                }
            }
            return moved;
        }
    }
}
