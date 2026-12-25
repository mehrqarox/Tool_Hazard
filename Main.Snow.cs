using System.Diagnostics;

namespace Tool_Hazard;

public partial class Main
{
    private static bool ChristmasSeason(DateTime day) =>
        day.Month == 12 || (day.Month == 1 && day.Day <= 6);

    private void InitializeSnow()
    {
        DoubleBuffered = true;
        var menu = new ToolStripMenuItem("Christmas snow");
        var automatic = new ToolStripMenuItem("Automatic (Dec 1 – Jan 6)");
        var preview = new ToolStripMenuItem("Show now");
        var off = new ToolStripMenuItem("Off");
        menu.DropDownItems.AddRange(new ToolStripItem[] { automatic, preview, off });
        toolStripMenuItem2.DropDownItems.Add(menu);
        var timer = new System.Windows.Forms.Timer { Interval = 40 };
        var clock = new Stopwatch();
        var flakes = Enumerable.Range(0, 400).Select(i => (
            X: Random.Shared.NextSingle(), Y: Random.Shared.NextSingle(),
            Phase: Random.Shared.NextSingle()*MathF.Tau, Layer: i%3)).ToArray();
        var brushes = new[] { new SolidBrush(Color.FromArgb(95,230,240,255)),
            new SolidBrush(Color.FromArgb(160,245,250,255)), new SolidBrush(Color.FromArgb(220,255,255,255)) };
        bool active = false;
        DateTime checkedDay = default;
        void RefreshSnow()
        {
            checkedDay = DateTime.Today;
            active = preview.Checked || (automatic.Checked && ChristmasSeason(checkedDay));
            if (active && Visible && WindowState != FormWindowState.Minimized)
            {
                clock.Start();
                timer.Interval = 40;
                timer.Start();
            }
            else
            {
                clock.Stop();
                timer.Interval = 60000;
                timer.Enabled = automatic.Checked && Visible && WindowState != FormWindowState.Minimized;
            }
            Invalidate(false);
        }
        void SelectMode(ToolStripMenuItem mode)
        {
            automatic.Checked = mode == automatic;
            preview.Checked = mode == preview;
            off.Checked = mode == off;
            RefreshSnow();
        }
        automatic.Click += (_,_) => SelectMode(automatic);
        preview.Click += (_,_) => SelectMode(preview);
        off.Click += (_,_) => SelectMode(off);
        VisibleChanged += (_,_) => RefreshSnow();
        Resize += (_,_) => RefreshSnow();
        timer.Tick += (_,_) =>
        {
            if (DateTime.Today != checkedDay) RefreshSnow();
            else if (active) Invalidate(false);
        };
        Paint += (_,e) =>
        {
            if (!active || BackgroundImage == null) return;
            float t = (float)clock.Elapsed.TotalSeconds;
            float dpi = DeviceDpi / 96f;
            int count = Math.Clamp((int)(ClientSize.Width*(float)ClientSize.Height/(4400*dpi*dpi)), 24, flakes.Length);
            var state = e.Graphics.Save();
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            for (int i = 0; i < count; i++)
            {
                var f = flakes[i];
                float d = (1.6f + f.Layer*1.2f)*dpi;
                float span = ClientSize.Height + 2*d;
                float y = (f.Y*span + t*(23 + 16*f.Layer + f.Phase)*dpi)%span - d;
                float x = f.X*ClientSize.Width + dpi*(16*MathF.Sin(t*0.66f+f.Phase)+7*MathF.Sin(t*0.27f+f.Y*8));
                e.Graphics.FillEllipse(brushes[f.Layer],x,y,d,d);
            }
            e.Graphics.Restore(state);
        };
        Disposed += (_,_) =>
        {
            timer.Dispose();
            foreach(var brush in brushes) brush.Dispose();
        };
        SelectMode(Environment.GetCommandLineArgs().Contains("--preview-snow") && !ChristmasSeason(DateTime.Today)
            ? preview : automatic);
    }
}
