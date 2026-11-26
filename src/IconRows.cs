using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using Microsoft.Win32;

namespace FencesPrimary
{
    // These offsets belong to the Fences content grid. Explorer's desktop ListView has a
    // different pitch on mixed-DPI desktops, and the Fence title is above the content rectangle.
    internal sealed class IconRows
    {
        internal sealed class Contents
        {
            internal readonly int SourceWidth;
            internal readonly List<int> Tops = new List<int>();
            internal Contents(int sourceWidth) { SourceWidth = sourceWidth; }
        }

        private readonly int stepX, stepY;
        private readonly Dictionary<string, Contents> items;
        internal IconRows(int x, int y, Dictionary<string, Contents> groups)
        { stepX = x; stepY = y; items = groups; }

        internal static IconRows Read(Fences fences)
        {
            var byId = fences.Rows.ToDictionary(g => g.Id, g => new Contents(g.Box.W));
            using (var icons = Registry.CurrentUser.OpenSubKey(Fences.Root + "Icons"))
            {
                if (icons != null) foreach (string name in icons.GetValueNames())
                {
                    if (name.Length == 0) continue;
                    var raw = icons.GetValue(name) as string;
                    if (raw == null) continue;
                    var fields = raw.Split(new[] { '|' }, 6);
                    Contents group;
                    int y;
                    if (fields.Length > 4 && byId.TryGetValue(fields[0], out group) &&
                        int.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out y))
                        group.Tops.Add(y);
                }
            }
            return new IconRows(fences.SpacingX, fences.SpacingY, fences.Rows.ToDictionary(g => g.Box.Key, g => byId[g.Id]));
        }

        internal bool SamePitch(Fences f) { return stepX == f.SpacingX && stepY == f.SpacingY; }

        internal string Measure(Box b)
        {
            if (stepX <= 4 || stepY <= 4) return "grid pending";
            var s = Size(b);
            Contents group;
            if (s.Total == 0 || !items.TryGetValue(b.Key, out group)) return "no desktop icon rows";
            int complete = Math.Max(0, (b.H - 2 * s.Inset) / stepY);
            return String.Format("icons={0} rows={1} complete={2} pitch={3} inset={4} lastRowTop={5}",
                group.Tops.Count, s.Total, Math.Min(s.Total, complete), stepY, s.Inset, s.Inset + (s.Total - 1) * stepY);
        }

        private sealed class Slot
        {
            internal Box Box;
            internal int X, Y, H, Inset, Rows, Total;
            internal int CellHeight(int rows, int pitch) { return 2 * Inset + rows * pitch; }
        }

        private Slot Size(Box b)
        {
            var s = new Slot { Box = b, X = b.X, Y = b.Y, H = b.H, Inset = 2 };
            Contents group;
            if (!items.TryGetValue(b.Key, out group) || group.Tops.Count == 0) return s;
            // Prefer the first measured grid line, even when the first occupied row is lower.
            int first = group.Tops.Where(y => y >= 0).DefaultIfEmpty(2).Min();
            int phase = first % stepY;
            s.Inset = phase <= Math.Max(4, stepY / 12) ? phase : 2;
            // The vertical inset does not reduce the available horizontal cell count.
            int columns = Math.Max(1, b.W / stepX);
            s.Total = (int)Math.Ceiling(group.Tops.Count / (double)columns);
            if (b.W == group.SourceWidth && group.Tops.All(y => y >= 0 &&
                (long)y <= (long)(group.Tops.Count + 1) * stepY && (y - s.Inset) % stepY == 0))
                s.Total = 1 + (group.Tops.Max() - s.Inset) / stepY;
            int body = Math.Max(0, b.H - 2 * s.Inset);
            int whole = body / stepY;
            // A one-pixel resize jitter at the boundary should not add an entire row.
            int requested = whole + (body % stepY > Math.Max(1, s.Inset) ? 1 : 0);
            s.Rows = Math.Max(1, Math.Min(s.Total, requested));
            int aligned = s.CellHeight(s.Rows, stepY);
            s.H = s.Rows == s.Total ? Math.Max(b.H, aligned) : aligned;
            return s;
        }

        private bool Place(List<Slot> lane, int top, int bottom, int gap)
        {
            lane.Sort((a, b) => a.Box.Y != b.Box.Y ? a.Box.Y.CompareTo(b.Box.Y) : a.Box.X.CompareTo(b.Box.X));
            long excess = lane.Sum(s => (long)s.H) + (lane.Count - 1) * gap - (bottom - top);
            // Use blank space below a completely visible group before removing any visible row.
            foreach (var s in lane.Where(s => s.Total > 0).OrderByDescending(s => s.H - s.CellHeight(s.Rows, stepY)))
            {
                if (excess <= 0) break;
                int take = (int)Math.Min(excess, s.H - s.CellHeight(s.Rows, stepY));
                s.H -= take;
                excess -= take;
            }
            while (excess > 0)
            {
                // A group that already scrolls can yield a row before its neighbour loses one.
                var s = lane.Where(b => b.Rows > 1).OrderByDescending(b => b.Rows < b.Total)
                    .ThenByDescending(b => b.Rows).ThenByDescending(b => b.Total).FirstOrDefault();
                if (s == null) return false;
                int shorter = s.CellHeight(--s.Rows, stepY);
                excess -= s.H - shorter;
                s.H = shorter;
            }
            int latest = bottom - lane.Sum(s => s.H) - (lane.Count - 1) * gap;
            foreach (var s in lane)
            {
                s.Y = Math.Max(top, Math.Min(latest, s.Box.Y));
                top = s.Y + s.H + gap;
                latest += s.H + gap;
            }
            return true;
        }

        internal Layout FitCentered(Layout input, Rectangle work)
        {
            if (input.Groups.Count == 0) return input;
            // Move a saved layout into the work area before row fitting to preserve its spacing.
            var fitted = Fit(Arrange.CenterVertically(input, work), work);
            int title = Arrange.TitleHeight(input.Dpi);
            if (Arrange.VisibleHeight(fitted) > work.Height && work.Height > title + 1)
            {
                var body = Rectangle.FromLTRB(work.Left, work.Top + title, work.Right, work.Bottom);
                fitted = Fit(Arrange.Generate(fitted, fitted, body), body);
            }
            return Arrange.CenterVertically(fitted, work);
        }

        private static int GroupIndex(List<Box> groups, string name)
        {
            var matches = groups.Where(b => String.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            return matches.Count == 1 ? groups.IndexOf(matches[0]) : -1;
        }

        // Try these two viewport sizes without changing the other groups' heights.
        private static Layout PlacePair(Layout input, Rectangle work, int[] xs, int ti, int ci,
            int toolsHeight, int codingHeight, int pad)
        {
            var boxes = input.Groups.Select((b,i) => b.At(new Rectangle(xs[i], b.Y, b.W,
                i == ti ? toolsHeight : i == ci ? codingHeight : b.H))).ToList();
            int title = Arrange.TitleHeight(input.Dpi), gap = title + pad;
            // Transfer complete rows within a stack while preserving both of its outer edges.
            if (xs[ti] == xs[ci] && boxes.Select((b,i) => b.X == input.Groups[i].X).All(same => same) &&
                toolsHeight + codingHeight == input.Groups[ti].H + input.Groups[ci].H)
            {
                int first = boxes[ti].Y < boxes[ci].Y ? ti : ci, second = first == ti ? ci : ti;
                boxes[second].Y += boxes[first].H - input.Groups[first].H;
                var visible = boxes.Select(b => Rectangle.FromLTRB(b.X,b.Y-title,b.Rect.Right,b.Rect.Bottom)).ToList();
                if (new[] {ti,ci}.All(i => work.Contains(visible[i]) &&
                    !visible.Where((r,j) => j != i && visible[i].IntersectsWith(r)).Any()))
                    return new Layout { Width = input.Width, Height = input.Height, Dpi = input.Dpi, Groups = boxes };
                boxes[second].Y = input.Groups[second].Y;
            }
            var lanes = new List<List<int>>();
            foreach (int i in Enumerable.Range(0, boxes.Count).OrderBy(i => xs[i]))
            {
                var last = lanes.LastOrDefault();
                if (last == null || xs[i] >= last.Max(j => boxes[j].Rect.Right))
                { last = new List<int>(); lanes.Add(last); }
                last.Add(i);
            }
            foreach (var lane in lanes)
            {
                var order = lane.OrderBy(i => boxes[i].Y).ThenBy(i => i == ti ? 0 : 1).ToList();
                if (order.All(i => boxes[i].Rect == input.Groups[i].Rect)) continue;
                int earliest = work.Top + gap;
                int latest = work.Bottom - pad - order.Sum(i => boxes[i].H) - (order.Count - 1) * gap;
                if (latest < earliest) return null;
                int prev = -1;
                foreach (int i in order)
                {
                    var b = boxes[i];
                    int wanted = b.Y;
                    if (((i == ci && prev == ti) || (i == ti && prev == ci)) &&
                        xs[i] == input.Groups[i].X && xs[prev] == input.Groups[prev].X &&
                        input.Groups[i].X == input.Groups[prev].X)
                    {
                        int oldGap = input.Groups[i].Y - input.Groups[prev].Rect.Bottom;
                        wanted = boxes[prev].Rect.Bottom + Math.Max(gap, oldGap);
                    }
                    b.Y = Math.Max(earliest, Math.Min(wanted, latest));
                    earliest = b.Rect.Bottom + gap;
                    latest += b.H + gap;
                    prev = i;
                }
            }
            return new Layout { Width = input.Width, Height = input.Height, Dpi = input.Dpi, Groups = boxes };
        }

        private Layout FitPair(Layout input, Rectangle work, int ti, int ci, List<int[]> positions,
            int toolsInset, int codingInset, int oldToolsRows, int oldCodingRows, int pad)
        {
            int preferred = Math.Max(2, Math.Min(3, oldCodingRows));
            foreach (int codingRows in new[] {preferred, 5 - preferred})
            {
                int desired = Math.Max(codingRows + 1, oldToolsRows + oldCodingRows - codingRows);
                for (int toolsRows = Math.Min(desired, work.Height / stepY); toolsRows > codingRows; toolsRows--)
                {
                    Layout best = null;
                    long leastMovement = Int64.MaxValue;
                    foreach (var xs in positions)
                    {
                        var trial = PlacePair(input, work, xs, ti, ci, 2 * toolsInset + toolsRows * stepY,
                            2 * codingInset + codingRows * stepY, pad);
                        if (trial == null) continue;
                        long movement = trial.Groups.Select((b,i) => (long)Math.Abs(b.X - input.Groups[i].X) +
                            Math.Abs(b.Y - input.Groups[i].Y)).Sum();
                        if (movement < leastMovement) { best = trial; leastMovement = movement; }
                    }
                    if (best != null) return best;
                }
            }
            return null;
        }

        internal Layout Fit(Layout input, Rectangle work)
        {
            var fitted = FitRows(input, work);
            if (stepX <= 4 || stepY <= 4 || work.Width < 1 || work.Height < 1) return fitted;
            var groups = fitted.Groups;
            int ti = GroupIndex(groups, "Tools");
            int ci = GroupIndex(groups, "Coding");
            if (ti < 0 || ci < 0 || ti == ci) return fitted;
            var tools = Size(groups[ti]);
            var coding = Size(groups[ci]);
            int tr = Math.Max(1, (tools.Box.H - 2 * tools.Inset + stepY / 2) / stepY);
            int cr = Math.Max(1, (coding.Box.H - 2 * coding.Inset + stepY / 2) / stepY);
            if ((cr == 2 || cr == 3) && tr > cr && tools.Box.H == tools.CellHeight(tr, stepY) &&
                coding.Box.H == coding.CellHeight(cr, stepY)) return fitted;
            var original = groups.Select(b => b.X).ToArray();
            int pad = Math.Max(2, (int)Math.Round(4 * fitted.Dpi / 96.0));
            var positions = new List<int[]> { original };
            var plan = FitPair(fitted, work, ti, ci, positions, tools.Inset, coding.Inset, tr, cr, pad);
            if (plan != null) return plan;
            // On a short desktop, first try moving a single group between the existing columns.
            var columns = original.Distinct().OrderBy(x => x).ToArray();
            positions.Clear();
            for (int i = 0; i < groups.Count; i++) foreach (int x in columns.Where(x => x != original[i]))
            {
                var moved = (int[])original.Clone(); moved[i] = x; positions.Add(moved);
            }
            plan = FitPair(fitted, work, ti, ci, positions, tools.Inset, coding.Inset, tr, cr, pad);
            if (plan != null) return plan;
            positions.Clear();
            var swapped = (int[])original.Clone(); swapped[ti] = original[ci]; swapped[ci] = original[ti];
            if (original[ti] != original[ci]) positions.Add(swapped);
            foreach (int i in new[] {ti,ci})
            {
                int width = groups[i].W;
                var free = groups.SelectMany(b => new[] {b.X - width - pad, b.Rect.Right + pad})
                    .Concat(new[] {work.Left, work.Right - width}).Distinct();
                foreach (int x in free.Where(x => x >= work.Left && x + width <= work.Right &&
                    groups.All(b => x >= b.Rect.Right || x + width <= b.X)))
                {
                    var moved = (int[])original.Clone(); moved[i] = x; positions.Add(moved);
                }
            }
            return FitPair(fitted, work, ti, ci, positions, tools.Inset, coding.Inset, tr, cr, pad) ?? fitted;
        }

        private Layout FitRows(Layout input, Rectangle work)
        {
            if (stepX <= 4 || work.Width < 1 || work.Height < 1) return input;
            input = Arrange.ThreeColumns(input, work, stepX);
            if (stepY <= 4) return input;
            var slots = input.Groups.Select(Size).ToList();
            if (!slots.Any(s => s.Total > 0)) return input;
            int title = Arrange.TitleHeight(input.Dpi);
            int pad = Math.Max(2, (int)Math.Round(4 * input.Dpi / 96.0));
            int top = work.Top + title, bottom = work.Bottom - pad;
            if (bottom <= top) return input;
            var lanes = new List<List<Slot>>();
            foreach (var s in slots.OrderBy(s => s.X))
            {
                var lane = lanes.LastOrDefault();
                if (lane == null || s.X >= lane.Max(b => b.X + b.Box.W))
                { lane = new List<Slot>(); lanes.Add(lane); }
                lane.Add(s);
            }
            bool fits = true;
            foreach (var lane in lanes)
            {
                // Leave already clean layouts, including intentionally close custom stacks, alone.
                if (lane.All(s => s.H == s.Box.H && s.Y >= work.Top && s.Y + s.H <= work.Bottom)) continue;
                if (!Place(lane, top, bottom, title)) { fits = false; break; }
            }
            if (!fits)
            {
                // A short screen may have room horizontally for a different set of whole-row stacks.
                int width = slots.Max(s => s.Box.W);
                int maxColumns = Math.Min(slots.Count, (work.Width + pad) / (width + pad));
                for (int cols = 2; cols <= maxColumns && !fits; cols++)
                {
                    var trial = input.Groups.OrderBy(b => b.X).ThenBy(b => b.Y).Select(Size).ToList();
                    var buckets = Enumerable.Range(0, cols).Select(i => new List<Slot>()).ToArray();
                    foreach (var s in trial.OrderByDescending(s => s.H))
                    {
                        var bucket = buckets.OrderBy(column => column.Sum(b => (long)b.H + title)).First();
                        bucket.Add(s);
                    }
                    fits = buckets.All(column => Place(column, top, bottom, title));
                    if (!fits) continue;
                    var ordered = buckets.OrderBy(column => column.Average(s => (double)s.Box.X)).ToList();
                    for (int j = 0; j < cols; j++) foreach (var s in ordered[j])
                        s.X = work.Left + j * (work.Width - width) / (cols - 1) + (j == cols - 1 ? width - s.Box.W : 0);
                    slots = trial;
                }
            }
            if (!fits)
            {
                // If even one row per group cannot fit at the requested widths, retain the user's
                // placement and complete as many rows as each physical viewport can accommodate.
                slots = input.Groups.Select(Size).ToList();
                foreach (var s in slots)
                {
                    int available = Math.Min(s.Box.H, work.Bottom - s.Box.Y);
                    int rows = (available - 2 * s.Inset) / stepY;
                    s.H = s.Total > 0 && rows > 0 && s.Total > rows ? s.CellHeight(rows, stepY) : s.Box.H;
                }
            }
            var result = new Layout { Width = input.Width, Height = input.Height, Dpi = input.Dpi };
            result.Groups = slots.Select(s => s.Box.At(new Rectangle(s.X, s.Y, s.Box.W, s.H))).ToList();
            return result.Fits() ? result : input;
        }
    }
}
