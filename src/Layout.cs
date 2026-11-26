using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Xml.Serialization;

namespace FencesPrimary
{
    public class Box
    {
        [XmlAttribute] public string Key;
        [XmlAttribute] public string Name;
        [XmlAttribute] public int X, Y, W, H;
        [XmlIgnore] public Rectangle Rect { get { return new Rectangle(X, Y, W, H); } }

        public Box At(Rectangle r)
        {
            return new Box { Key = Key, Name = Name, X = r.X, Y = r.Y, W = r.Width, H = r.Height };
        }
    }

    public class Layout
    {
        [XmlAttribute] public int Width, Height, Dpi;
        [XmlElement("Group")] public List<Box> Groups = new List<Box>();
        [XmlIgnore] public string Mode { get { return Width + "x" + Height + "-" + Dpi + "dpi"; } }

        public bool Fits()
        {
            if (Width <= 0 || Height <= 0 || Dpi <= 0 || Groups.Count == 0) return false;
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return Groups.All(b => !String.IsNullOrEmpty(b.Key) && ids.Add(b.Key) &&
                b.W > 0 && b.H > 0 && b.X >= 0 && b.Y >= 0 &&
                (long)b.X + b.W <= Width && (long)b.Y + b.H <= Height);
        }

        public bool SameAs(Layout other)
        {
            if (other == null || Mode != other.Mode || Groups.Count != other.Groups.Count) return false;
            var byKey = other.Groups.ToDictionary(b => b.Key, StringComparer.OrdinalIgnoreCase);
            return Groups.All(b => byKey.ContainsKey(b.Key) && b.Rect == byKey[b.Key].Rect);
        }
    }

    internal static class Profiles
    {
        private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(Layout));
        internal static readonly string DirectoryPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FencesPrimaryLayouts");
        internal static string SeedPath { get { return Path.Combine(DirectoryPath, "original-layout.xml"); } }
        internal static string PathFor(Layout mode)
        {
            return Path.Combine(DirectoryPath, "profiles", mode.Mode + ".xml");
        }

        internal static Layout Read(string path)
        {
            if (!File.Exists(path)) return null;
            try { return ReadFile(path); }
            catch (Exception ex)
            {
                if (!(ex is InvalidOperationException) && !(ex is InvalidDataException)) throw;
                if (!File.Exists(path + ".previous")) throw;
                return ReadFile(path + ".previous");
            }
        }

        private static Layout ReadFile(string path)
        {
            using (var input = File.OpenRead(path))
            {
                var layout = (Layout)Serializer.Deserialize(input);
                if (!layout.Fits()) throw new InvalidDataException("Invalid saved layout: " + path);
                return layout;
            }
        }

        internal static void Write(string path, Layout layout)
        {
            if (!layout.Fits()) throw new InvalidDataException("Layout is outside the primary screen.");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    Serializer.Serialize(file, layout);
                    file.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, path + ".previous");
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    internal static class Arrange
    {
        private static int Px(double value) { return (int)Math.Round(value, MidpointRounding.AwayFromZero); }
        private static int Limit(int value, int low, int high) { return Math.Max(low, Math.Min(high, value)); }

        // Fences stores the content Y below its title band.
        internal static int TitleHeight(int dpi) { return Math.Max(1, Px(28.0 * dpi / 96)); }

        internal static int VisibleHeight(Layout layout)
        {
            return layout.Groups.Max(b => b.Rect.Bottom) - layout.Groups.Min(b => b.Y) + TitleHeight(layout.Dpi);
        }

        internal static Layout CenterVertically(Layout layout, Rectangle work)
        {
            if (layout.Groups.Count == 0) return layout;
            int free = work.Height - VisibleHeight(layout);
            if (free < 0) return layout;
            // Put the odd pixel below. The same input stays in place on every subsequent restore.
            int shift = work.Top + free / 2 + TitleHeight(layout.Dpi) - layout.Groups.Min(b => b.Y);
            if (shift == 0) return layout;
            var centered = new Layout { Width = layout.Width, Height = layout.Height, Dpi = layout.Dpi };
            centered.Groups = layout.Groups.Select(b => b.At(new Rectangle(b.X, b.Y + shift, b.W, b.H))).ToList();
            return centered;
        }

        internal static bool UsableNative(Layout existing, Layout baseline, int spacingX, int spacingY)
        {
            if (existing == null || existing.Groups.Count != baseline.Groups.Count) return false;
            var byKey = baseline.Groups.ToDictionary(b => b.Key);
            double factor = (double)existing.Dpi / baseline.Dpi;
            foreach (var b in existing.Groups)
            {
                Box initial;
                if (!byKey.TryGetValue(b.Key, out initial)) return false;
                // Keep custom sizes that can still show the original number of whole icon columns and a row.
                int initialWidth = Math.Max(1, Px(initial.W * factor));
                int minWidth = Math.Min(initialWidth, Math.Max(1, initialWidth / spacingX) * spacingX);
                if (b.W < Math.Min(minWidth, existing.Width) || b.H < Math.Min(Px(initial.H * factor), spacingY) ||
                    existing.Groups.Any(o => o.Key != b.Key && o.Rect.IntersectsWith(b.Rect))) return false;
            }
            return true;
        }

        // A Fence rectangle starts below its title. Leave room above it on a newly arranged screen.
        internal static Layout ThreeColumns(Layout input, Rectangle work, int pitch)
        {
            int width = (int)Math.Min(work.Width, 3L * pitch);
            if (input.Groups.All(b => b.W == width && b.X >= work.Left && b.Rect.Right <= work.Right)) return input;
            var result = new Layout { Width = input.Width, Height = input.Height, Dpi = input.Dpi };
            bool grewOutsideOldBounds = false;
            foreach (var b in input.Groups)
            {
                // Hold the outer edge stationary, as when resizing a left or right stack by hand.
                int x = b.X - work.Left <= work.Right - b.Rect.Right ? b.X : b.Rect.Right - width;
                x = Limit(x, work.Left, work.Right - width);
                grewOutsideOldBounds |= x < b.X || x + width > b.Rect.Right;
                result.Groups.Add(b.At(new Rectangle(x, b.Y, width, b.H)));
            }
            if (grewOutsideOldBounds && result.Groups.Any(b => result.Groups.Any(o =>
                b != o && b.Rect.IntersectsWith(o.Rect)))) return Generate(result, result, work, width);
            return result;
        }

        internal static Layout Generate(Layout basis, Layout target, Rectangle work, int columnWidth = 0)
        {
            var result = new Layout { Width = target.Width, Height = target.Height, Dpi = target.Dpi };
            double factor = (double)target.Dpi / basis.Dpi;
            int pad = Math.Min(Px(10 * target.Dpi / 96.0), Math.Min(work.Width, work.Height) / 12);
            int title = Math.Min(Px(27 * target.Dpi / 96.0), work.Height / 12);
            int horizontalPad = columnWidth == 0 ? pad : Math.Min(pad, (work.Width - columnWidth) / 2);
            var area = Rectangle.FromLTRB(work.Left + horizontalPad, work.Top + pad + title,
                work.Right - horizontalPad, work.Bottom - pad);
            int gapX = Math.Max(1, pad), gapY = Math.Max(1, title + pad / 2);
            var desired = new List<Box>();
            foreach (var box in basis.Groups)
            {
                int w = Limit(Px(box.W * factor), 1, area.Width);
                int h = Limit(Px(box.H * factor), 1, area.Height);
                double x = box.X / (double)Math.Max(1, basis.Width - box.W);
                double y = box.Y / (double)Math.Max(1, basis.Height - box.H);
                var rect = new Rectangle(area.X + Limit(Px(x * (area.Width - w)), 0, area.Width - w),
                    area.Y + Limit(Px(y * (area.Height - h)), 0, area.Height - h), w, h);
                desired.Add(box.At(rect));
            }

            // On a large screen keep the original left/right anchoring and each group's own size.
            if (!desired.Any(a => desired.Any(b => a != b &&
                Rectangle.Inflate(a.Rect, (gapX + 1) / 2, (gapY + 1) / 2).IntersectsWith(
                    Rectangle.Inflate(b.Rect, gapX / 2, gapY / 2)))))
            {
                result.Groups = desired;
                return result;
            }

            // A slightly tighter vertical gap should never shuffle the left and right stacks.
            var lanes = new List<List<Box>>();
            foreach (var b in desired.OrderBy(b => b.X))
            {
                var last = lanes.LastOrDefault();
                if (last == null || b.X >= last.Max(o => o.Rect.Right) + gapX)
                { last = new List<Box>(); lanes.Add(last); }
                last.Add(b);
            }
            if (lanes.All(lane => lane.Sum(b => (long)b.H) + (lane.Count - 1) * gapY <= area.Height))
            {
                foreach (var lane in lanes)
                {
                    var sorted = lane.OrderBy(b => b.Y).ToArray();
                    int earliest = area.Top;
                    int latest = area.Bottom - sorted.Sum(b => b.H) - (sorted.Length - 1) * gapY;
                    foreach (var b in sorted)
                    {
                        int y = Limit(b.Y, earliest, latest);
                        result.Groups.Add(b.At(new Rectangle(b.X, y, b.W, b.H)));
                        earliest = y + b.H + gapY;
                        latest += b.H + gapY;
                    }
                }
                return result;
            }

            // Reflow shorter screens into more columns before shortening scrollable groups.
            int width = desired.Max(b => b.W);
            int maxCols = Math.Min(desired.Count, Math.Max(1, (area.Width + gapX) / (width + gapX)));
            long totalHeight = desired.Sum(b => (long)b.H + gapY);
            int needed = (int)Math.Ceiling((double)totalHeight / (area.Height + gapY));
            // Keep the two edges when a single stack would erase the original left/right grouping.
            bool bothEdges = desired.Min(b => b.X) + width <= desired.Max(b => b.X);
            int count = Limit(Math.Max(bothEdges ? 2 : 1, needed), 1, maxCols);
            var columns = Enumerable.Range(0, count).Select(i => new List<Box>()).ToList();
            var loads = new int[count];
            foreach (var box in desired.OrderByDescending(b => b.H).ThenBy(b => b.X).ThenBy(b => b.Y))
            {
                int i = Enumerable.Range(0, count).OrderBy(j => loads[j])
                    .ThenBy(j => Math.Abs(ColumnX(area, width, j, count) - box.X)).First();
                columns[i].Add(box);
                loads[i] += box.H + gapY;
            }
            columns = columns.OrderBy(c => c.Average(b => (double)b.X)).ToList();
            for (int i = 0; i < count; i++)
            {
                var column = columns[i].OrderBy(b => b.Y).ThenBy(b => b.X).ToList();
                int spacing = column.Count == 1 ? 0 : Math.Min(gapY, (area.Height - column.Count) / (column.Count - 1));
                int available = area.Height - spacing * (column.Count - 1);
                int total = column.Sum(b => b.H);
                int y = area.Top;
                for (int j = 0; j < column.Count; j++)
                {
                    var box = column[j];
                    int h = Math.Max(1, Math.Min(box.H, Px(available * (double)box.H / total)));
                    h = Math.Min(h, available - (column.Count - j - 1));
                    int x = ColumnX(area, width, i, count);
                    if (count > 1 && i == count - 1) x += width - box.W;
                    result.Groups.Add(box.At(new Rectangle(x, y, box.W, h)));
                    y += h + spacing;
                    available -= h;
                    total -= box.H;
                }
            }
            return result;
        }

        private static int ColumnX(Rectangle area, int width, int index, int count)
        {
            return count == 1 ? area.Left : area.Left + Px((double)index * (area.Width - width) / (count - 1));
        }

        // New Fences get a free spot without disturbing previously saved Fences whenever space permits.
        internal static bool AddInFreeSpace(Layout layout, Box box, Rectangle work)
        {
            var occupied = layout.Groups.Select(b => b.Rect).ToList();
            int w = Math.Min(work.Width, Math.Max(1, box.W)), h = Math.Min(work.Height, Math.Max(1, box.H));
            int gap = Math.Max(1, Px(26 * layout.Dpi / 96.0));
            var xs = new List<int> { box.X, work.Left, work.Right - w };
            var ys = new List<int> { box.Y, work.Top + gap, work.Bottom - h };
            xs.AddRange(occupied.SelectMany(r => new[] { r.Right + gap, r.Left - w - gap }));
            ys.AddRange(occupied.SelectMany(r => new[] { r.Bottom + gap, r.Top - h - gap }));
            foreach (int y in ys.Distinct())
            foreach (int x in xs.Distinct())
            {
                var r = new Rectangle(x, y, w, h);
                if (work.Contains(r) && occupied.All(o => !Rectangle.Inflate(o, gap / 2, gap).IntersectsWith(r)))
                {
                    layout.Groups.Add(box.At(r));
                    return true;
                }
            }
            return false;
        }
    }
}
