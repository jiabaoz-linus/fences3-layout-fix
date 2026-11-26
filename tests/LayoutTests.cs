using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;

namespace FencesPrimary
{
    internal static class LayoutTests
    {
        private static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }

        private static Box Fence(string name, int x, int y, int width, int height)
        {
            return new Box { Key = "example-" + name, Name = name, X = x, Y = y, W = width, H = height };
        }

        private static IconRows Grid(Layout layout, int dx, int dy)
        {
            var contents = new Dictionary<string, IconRows.Contents>();
            foreach (var box in layout.Groups)
            {
                var item = new IconRows.Contents(box.W);
                int count = box.Name == "Tools" ? 36 : box.Name == "Coding" ? 24 : 6;
                for (int i = 0; i < count; ++i) item.Tops.Add(2 + (i / 3) * dy);
                contents.Add(box.Key, item);
            }
            return new IconRows(dx, dy, contents);
        }

        private static Layout Example(Size size, int dpi, int dx, int dy)
        {
            int width = 3 * dx + 12, right = size.Width - 24 - width;
            int title = Arrange.TitleHeight(dpi), y = title + 12, twoRows = 4 + 2 * dy;
            var layout = new Layout { Width = size.Width, Height = size.Height, Dpi = dpi };
            layout.Groups.Add(Fence("Inbox", 24, y, width, twoRows));
            layout.Groups.Add(Fence("Tools", right, y, width, twoRows));
            layout.Groups.Add(Fence("Coding", right, y + twoRows + title + 12, width, 4 + 5 * dy));
            return layout;
        }

        private static void Verify(Layout result, Rectangle work, int dx, int dy)
        {
            Check(result.Fits() && result.Groups.Count == 3, "Invalid group set or screen bounds");
            var tools = result.Groups.Single(b => b.Name == "Tools");
            var coding = result.Groups.Single(b => b.Name == "Coding");
            Check(coding.H == 4 + 2 * dy || coding.H == 4 + 3 * dy, "Coding must use two or three complete rows");
            Check(tools.H > coding.H && (tools.H - 4) % dy == 0, "Tools must be taller and show whole rows");
            int title = Arrange.TitleHeight(result.Dpi);
            var visible = result.Groups.Select(b => Rectangle.FromLTRB(b.X, b.Y - title, b.Rect.Right, b.Rect.Bottom)).ToArray();
            for (int i = 0; i < visible.Length; i++)
            {
                Check(visible[i].Width == 3 * dx && work.Contains(visible[i]), "Wrong width or clipped title");
                Check(!visible.Take(i).Any(visible[i].IntersectsWith), "Overlapping fences");
            }
            int upper = visible.Min(r => r.Top) - work.Top, lower = work.Bottom - visible.Max(r => r.Bottom);
            Check(lower >= upper && lower - upper <= 1, "Vertical centering drift");
        }

        private static int Main()
        {
            try
            {
                int cases = 0;
                foreach (var size in new[] {new Size(1920,1080), new Size(2560,1440), new Size(3840,2160)})
                foreach (int dpi in new[] {96,120,144,168,192})
                {
                    int dx = 64 * dpi / 96, dy = 60 * dpi / 96;
                    var work = new Rectangle(0, 0, size.Width, size.Height - 48 * dpi / 96);
                    var seed = Example(size, dpi, dx, dy);
                    var grid = Grid(seed, dx, dy);
                    var first = grid.FitCentered(seed, work);
                    Verify(first, work, dx, dy);
                    Check(first.SameAs(grid.FitCentered(first, work)), "Repeated restore changed the layout");
                    var topBar = new Rectangle(0, size.Height - work.Height, work.Width, work.Height);
                    Verify(grid.FitCentered(first, topBar), topBar, dx, dy);
                    ++cases;
                }
                var screens = Screens.From(new List<Display> {
                    new Display {Device="example-primary", Bounds=new Rectangle(0,0,1920,1080), Work=new Rectangle(0,0,1920,1032), Dpi=96, Primary=true},
                    new Display {Device="example-secondary", Bounds=new Rectangle(-1280,0,1280,720), Work=new Rectangle(-1280,0,1280,680), Dpi=96}
                });
                Check(screens.Origin == new Point(1280,0), "Incorrect virtual desktop origin");
                var layout = Example(screens.Main.Bounds.Size, 96, 64, 60);
                var cache = Path.Combine(Path.GetTempPath(), "fences-layout-test-" + Guid.NewGuid().ToString("N") + ".xml");
                try
                {
                    Profiles.Write(cache, layout);
                    Check(layout.SameAs(Profiles.Read(cache)), "Profile round trip failed");
                }
                finally { if (File.Exists(cache)) File.Delete(cache); }
                Console.WriteLine("Passed {0} resolution/DPI combinations, taskbar placement, monitor offsets and profile round trip.", cases);
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
        }
    }
}
