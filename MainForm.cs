using System.Drawing.Drawing2D;

namespace Binaural3DVirtualizer;

public sealed class MainForm : Form
{
    private const double HeadRadius = BinauralEngine.HeadRadius; // 0.10

    private double _x = 0.0;
    private double _y = 0.0;
    private double _z = -0.60;
    private bool _dragging;

    private readonly BinauralEngine _engine = new();
    private readonly Panel _canvas;
    private readonly TrackBar _ySlider;
    private readonly Label _readoutLabel;
    private readonly Label _statusLabel;
    private readonly CheckBox _loopCheck;
    private readonly TrackBar _masterVolSlider;
    private readonly Label _masterVolLabel;

    public MainForm()
    {
        Text = "Binaural 3D Virtualizer";
        ClientSize = new Size(760, 645);
        BackColor = Color.FromArgb(24, 28, 34);
        ForeColor = Color.White;
        DoubleBuffered = true;
        MinimumSize = new Size(680, 600);

        _canvas = new DoubleBufferedPanel
        {
            Location = new Point(20, 20),
            Size = new Size(500, 500),
            BackColor = Color.FromArgb(18, 22, 28)
        };
        _canvas.Paint += Canvas_Paint;
        _canvas.MouseDown += Canvas_MouseDown;
        _canvas.MouseMove += Canvas_MouseMove;
        _canvas.MouseUp += (_, _) => _dragging = false;
        Controls.Add(_canvas);

        var yTitle = new Label
        {
            Text = "Y (Height)\n+1.0 Top",
            Location = new Point(536, 18),
            Size = new Size(90, 38),
            TextAlign = ContentAlignment.MiddleCenter
        };
        Controls.Add(yTitle);

        _ySlider = new TrackBar
        {
            Orientation = Orientation.Vertical,
            Minimum = -100,
            Maximum = 100,
            Value = 0,
            TickFrequency = 20,
            Location = new Point(560, 60),
            Size = new Size(45, 420)
        };
        _ySlider.ValueChanged += (_, _) =>
        {
            _y = _ySlider.Value / 100.0;
            ApplyHorizontalPushOut();
            SyncEngine();
            _canvas.Invalidate();
            UpdateReadout();
        };
        Controls.Add(_ySlider);

        var yBottom = new Label
        {
            Text = "-1.0 Bot",
            Location = new Point(536, 482),
            Size = new Size(90, 22),
            TextAlign = ContentAlignment.MiddleCenter
        };
        Controls.Add(yBottom);

        _readoutLabel = new Label
        {
            Location = new Point(630, 60),
            Size = new Size(120, 140),
            Font = new Font("Consolas", 9.5f),
            BackColor = Color.FromArgb(32, 37, 45),
            Padding = new Padding(8)
        };
        Controls.Add(_readoutLabel);

        var btnLoad = new Button
        {
            Text = "Load WAV",
            Location = new Point(20, 535),
            Size = new Size(100, 32),
            FlatStyle = FlatStyle.Flat
        };
        btnLoad.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog { Filter = "WAV Audio (*.wav)|*.wav" };
            if (dlg.ShowDialog() == DialogResult.OK)
            {
                _engine.LoadWav(dlg.FileName);
                _statusLabel.Text = $"Loaded: {Path.GetFileName(dlg.FileName)}";
            }
        };
        Controls.Add(btnLoad);

        var btnPlay = new Button
        {
            Text = "Play",
            Location = new Point(130, 535),
            Size = new Size(80, 32),
            FlatStyle = FlatStyle.Flat
        };
        btnPlay.Click += (_, _) => _engine.Play();
        Controls.Add(btnPlay);

        var btnStop = new Button
        {
            Text = "Stop",
            Location = new Point(220, 535),
            Size = new Size(80, 32),
            FlatStyle = FlatStyle.Flat
        };
        btnStop.Click += (_, _) => _engine.Stop();
        Controls.Add(btnStop);

        _loopCheck = new CheckBox
        {
            Text = "Loop",
            Checked = true,
            Location = new Point(315, 541),
            Size = new Size(65, 22)
        };
        _loopCheck.CheckedChanged += (_, _) => _engine.SetLoop(_loopCheck.Checked);
        Controls.Add(_loopCheck);

        var btnReset = new Button
        {
            Text = "Reset",
            Location = new Point(390, 535),
            Size = new Size(80, 32),
            FlatStyle = FlatStyle.Flat
        };
        btnReset.Click += (_, _) =>
        {
            _x = 0.0;
            _z = -0.60;
            _ySlider.Value = 0;
            _y = 0.0;
            SyncEngine();
            _canvas.Invalidate();
            UpdateReadout();
        };
        Controls.Add(btnReset);

        _masterVolLabel = new Label
        {
            Text = "Master Vol: 25%",
            Location = new Point(485, 526),
            Size = new Size(130, 18),
            ForeColor = Color.Gainsboro
        };
        Controls.Add(_masterVolLabel);

        _masterVolSlider = new TrackBar
        {
            Orientation = Orientation.Horizontal,
            Minimum = 0,
            Maximum = 100,
            Value = 25,
            TickFrequency = 25,
            Location = new Point(485, 543),
            Size = new Size(255, 34)
        };
        _masterVolSlider.ValueChanged += (_, _) =>
        {
            float vol = _masterVolSlider.Value / 100f;
            _engine.SetMasterVolume(vol);
            _masterVolLabel.Text = $"Master Vol: {_masterVolSlider.Value}%";
        };
        Controls.Add(_masterVolSlider);

        _statusLabel = new Label
        {
            Text = _engine.DatasetStatus,
            Location = new Point(20, 602),
            Size = new Size(720, 24),
            ForeColor = Color.Silver
        };
        Controls.Add(_statusLabel);

        // Sync initial UI state explicitly to engine
        _engine.SetMasterVolume(_masterVolSlider.Value / 100f);
        _engine.SetLoop(_loopCheck.Checked);
        SyncEngine();
        UpdateReadout();

        var defaultWav = Path.Combine(AppContext.BaseDirectory, "helicopter.wav");
        if (File.Exists(defaultWav))
        {
            try
            {
                _engine.LoadWav(defaultWav);
                _statusLabel.Text = $"{_engine.DatasetStatus} | Auto-loaded: helicopter.wav";
            }
            catch (Exception ex)
            {
                _statusLabel.Text = $"{_engine.DatasetStatus} | Failed to load helicopter.wav: {ex.Message}";
            }
        }
        FormClosed += (_, _) => _engine.Dispose();
    }

    private void Canvas_MouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        _dragging = true;
        UpdateSourceFromMouse(e.Location);
    }

    private void Canvas_MouseMove(object? sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        UpdateSourceFromMouse(e.Location);
    }

    private void UpdateSourceFromMouse(Point p)
    {
        double nx = (p.X / (double)_canvas.Width) * 2.0 - 1.0;
        double nz = 1.0 - (p.Y / (double)_canvas.Height) * 2.0;

        _x = Math.Clamp(nx, -1.0, 1.0);
        _z = Math.Clamp(nz, -1.0, 1.0);

        ApplyHorizontalPushOut();
        SyncEngine();
        _canvas.Invalidate();
        UpdateReadout();
    }

    private void ApplyHorizontalPushOut()
    {
        if (Math.Abs(_y) >= HeadRadius)
            return;

        double rSlice = Math.Sqrt(HeadRadius * HeadRadius - _y * _y);
        double rXz = Math.Sqrt(_x * _x + _z * _z);

        if (rXz < rSlice)
        {
            if (rXz < 1e-6)
            {
                _x = 0.0;
                _z = rSlice;
            }
            else
            {
                double scale = rSlice / rXz;
                _x *= scale;
                _z *= scale;
            }
        }
    }

    private void SyncEngine() => _engine.SetPosition(_x, _y, _z);

    private void UpdateReadout()
    {
        double d = Math.Sqrt(_x * _x + _y * _y + _z * _z);
        double gain = 1.0 / (1.0 + (Math.Max(d, HeadRadius) - HeadRadius) / (1.0 - HeadRadius));
        double rSlice = Math.Abs(_y) < HeadRadius ? Math.Sqrt(HeadRadius * HeadRadius - _y * _y) : 0.0;

        _readoutLabel.Text =
            $"X: {_x:+0.00;-0.00;0.00}\n" +
            $"Y: {_y:+0.00;-0.00;0.00}\n" +
            $"Z: {_z:+0.00;-0.00;0.00}\n\n" +
            $"d: {d:0.00}\n" +
            $"Gain: {gain * 100:0}%\n" +
            $"r_slice: {rSlice:0.00}";
    }

    private void Canvas_Paint(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int w = _canvas.Width;
        int h = _canvas.Height;

        using var gridPen = new Pen(Color.FromArgb(40, 48, 60), 1);
        using var axisPen = new Pen(Color.FromArgb(80, 95, 115), 1.5f);
        using var borderPen = new Pen(Color.FromArgb(140, 160, 185), 2);

        for (int i = 1; i < 10; i++)
        {
            int pos = i * w / 10;
            g.DrawLine(gridPen, pos, 0, pos, h);
            g.DrawLine(gridPen, 0, pos, w, pos);
        }

        g.DrawLine(axisPen, w / 2, 0, w / 2, h);
        g.DrawLine(axisPen, 0, h / 2, w, h / 2);
        g.DrawRectangle(borderPen, 1, 1, w - 2, h - 2);

        // Dummy head (R = 0.10)
        float cx = w / 2f;
        float cy = h / 2f;
        float headPx = (float)(HeadRadius * (w / 2.0));

        using var headBrush = new SolidBrush(Color.FromArgb(55, 70, 90));
        using var headPen = new Pen(Color.FromArgb(165, 200, 230), 2);
        g.FillEllipse(headBrush, cx - headPx, cy - headPx, headPx * 2, headPx * 2);
        g.DrawEllipse(headPen, cx - headPx, cy - headPx, headPx * 2, headPx * 2);

        // Nose indicator (+Z Front)
        PointF[] nose =
        {
            new(cx - 5, cy - headPx + 1),
            new(cx + 5, cy - headPx + 1),
            new(cx, cy - headPx - 8)
        };
        g.FillPolygon(Brushes.LightSteelBlue, nose);

        // Ears
        g.FillRectangle(Brushes.LightSteelBlue, cx - headPx - 4, cy - 6, 4, 12);
        g.FillRectangle(Brushes.LightSteelBlue, cx + headPx, cy - 6, 4, 12);

        // Dotted slice ring when |Y| < 0.10
        if (Math.Abs(_y) < HeadRadius)
        {
            float rSlicePx = (float)(Math.Sqrt(HeadRadius * HeadRadius - _y * _y) * (w / 2.0));
            using var slicePen = new Pen(Color.FromArgb(180, 120, 220, 255), 1.5f) { DashStyle = DashStyle.Dot };
            g.DrawEllipse(slicePen, cx - rSlicePx, cy - rSlicePx, rSlicePx * 2, rSlicePx * 2);
        }

        // Sound source white circle (scaled subtly by Y)
        float sx = (float)((_x + 1.0) * 0.5 * w);
        float sy = (float)((1.0 - _z) * 0.5 * h);
        float dotR = (float)(7 + _y * 3); // 4px at -1.0, 7px at 0.0, 10px at +1.0
        int alpha = (int)Math.Clamp(200 + _y * 55, 145, 255);

        using var srcBrush = new SolidBrush(Color.FromArgb(alpha, 255, 255, 255));
        using var glowPen = new Pen(Color.FromArgb(90, 130, 200, 255), 3);
        g.DrawEllipse(glowPen, sx - dotR - 2, sy - dotR - 2, (dotR + 2) * 2, (dotR + 2) * 2);
        g.FillEllipse(srcBrush, sx - dotR, sy - dotR, dotR * 2, dotR * 2);
    }

    private sealed class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel() => DoubleBuffered = true;
    }
}
