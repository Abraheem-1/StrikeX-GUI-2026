using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace HSS_GUI_Real_Data_with_ROS2
{
    // A single timestamped sample.
    internal struct Sample
    {
        public double T;     // seconds since plot start
        public double V;     // value
        public Sample(double t, double v) { T = t; V = v; }
    }

    public class ErrorPlotWindow : System.Windows.Window
    {
        // ── Config ──────────────────────────────────────────────
        private const double WindowSeconds = 20.0;  // rolling time window on X
        private const int HistoryLen = 800;   // max samples kept per series
        private const double AmplitudeWindowSec = 3.0;   // window for peak-to-peak readout
        private const double ErrAxisMin = 320.0; // auto error scale floor (px)
        private const double YawAxisDeg = 200.0; // right-axis range, yaw panel (deg)
        private const double PitchAxisDeg = 90.0;  // right-axis range, pitch panel (deg)

        // zoom presets for the error (pixel) axis; index < 0 means AUTO
        private static readonly double[] ZoomPresets = { 1000, 500, 320, 200, 150, 100, 50, 25 };
        private int zoomIndex = -1;

        // ── State ───────────────────────────────────────────────
        private readonly DateTime tStart = DateTime.Now;
        private bool frozen = false;
        private double freezeTime = 0;

        // ── Data buffers ────────────────────────────────────────
        private readonly List<Sample> exData = new();  // error_x
        private readonly List<Sample> eyData = new();  // error_y
        private readonly List<Sample> yawData = new();  // yaw_angle
        private readonly List<Sample> pitchData = new();  // pitch_angle

        // ── UI refs ─────────────────────────────────────────────
        private Canvas topCanvas;     // yaw panel
        private Canvas bottomCanvas;  // pitch panel
        private Button freezeBtn;
        private TextBlock scaleLabel;

        // ── Brushes ─────────────────────────────────────────────
        private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)); // light blue
        private static readonly Brush AngleBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xB7, 0x4D)); // orange
        private static readonly Brush GridBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A));
        private static readonly Brush ZeroBrush = new SolidColorBrush(Color.FromRgb(0x77, 0x77, 0x77));
        private static readonly Brush AmpBrush = new SolidColorBrush(Color.FromRgb(0x9C, 0xCC, 0x65)); // green
        private static readonly Brush PanelBg = new SolidColorBrush(Color.FromRgb(0x1A, 0x1B, 0x1F));
        private static readonly Brush BtnBg = new SolidColorBrush(Color.FromRgb(0x3A, 0x3D, 0x42));
        private static readonly Brush BarBg = new SolidColorBrush(Color.FromRgb(0x22, 0x24, 0x28));

        public ErrorPlotWindow()
        {
            Title = "StrikeX Live Debug — Yaw / Pitch";
            Width = 780;
            Height = 600;
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x16, 0x1A));

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });               // toolbar
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // yaw
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // pitch

            var toolbar = BuildToolbar();
            Grid.SetRow(toolbar, 0);
            root.Children.Add(toolbar);

            topCanvas = MakePanel("YAW", out var topBorder);
            bottomCanvas = MakePanel("PITCH", out var bottomBorder);
            Grid.SetRow(topBorder, 1);
            Grid.SetRow(bottomBorder, 2);
            root.Children.Add(topBorder);
            root.Children.Add(bottomBorder);

            Content = root;

            topCanvas.SizeChanged += (s, e) => RedrawAll();
            bottomCanvas.SizeChanged += (s, e) => RedrawAll();
        }

        // ── Toolbar ─────────────────────────────────────────────
        private Border BuildToolbar()
        {
            var bar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 6, 8, 6)
            };

            freezeBtn = MakeButton("⏸ Freeze", FreezeToggle_Click);
            bar.Children.Add(freezeBtn);
            bar.Children.Add(MakeButton("Zoom In", ZoomIn_Click));
            bar.Children.Add(MakeButton("Zoom Out", ZoomOut_Click));
            bar.Children.Add(MakeButton("Auto", ZoomAuto_Click));
            bar.Children.Add(MakeButton("Clear", Clear_Click));

            scaleLabel = new TextBlock
            {
                Text = "Scale: AUTO",
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Arial"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 0, 0)
            };
            bar.Children.Add(scaleLabel);

            return new Border
            {
                Background = BarBg,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x46, 0x49, 0x50)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = bar
            };
        }

        private Button MakeButton(string content, RoutedEventHandler handler)
        {
            var b = new Button
            {
                Content = content,
                Background = BtnBg,
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Arial"),
                FontSize = 12,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 0),
                MinWidth = 70
            };
            b.Click += handler;
            return b;
        }

        private Canvas MakePanel(string title, out Border border)
        {
            var canvas = new Canvas { ClipToBounds = true, Tag = title };
            border = new Border
            {
                Background = PanelBg,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x46, 0x49, 0x50)),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(8),
                CornerRadius = new CornerRadius(4),
                Child = canvas
            };
            return canvas;
        }

        // ── Button handlers ─────────────────────────────────────
        private void FreezeToggle_Click(object sender, RoutedEventArgs e)
        {
            frozen = !frozen;
            if (frozen)
            {
                freezeTime = Now();
                freezeBtn.Content = "▶ Live";
                freezeBtn.Background = new SolidColorBrush(Color.FromRgb(0xC8, 0x7A, 0x2A)); // orange = paused
            }
            else
            {
                freezeBtn.Content = "⏸ Freeze";
                freezeBtn.Background = BtnBg;
            }
            RedrawAll();
        }

        private void ZoomIn_Click(object sender, RoutedEventArgs e)
        {
            if (zoomIndex < 0) zoomIndex = 2;                               // enter manual at 320
            else if (zoomIndex < ZoomPresets.Length - 1) zoomIndex++;       // smaller scale = zoom in
            RedrawAll();
        }

        private void ZoomOut_Click(object sender, RoutedEventArgs e)
        {
            if (zoomIndex < 0) zoomIndex = 2;
            else if (zoomIndex > 0) zoomIndex--;                            // larger scale = zoom out
            RedrawAll();
        }

        private void ZoomAuto_Click(object sender, RoutedEventArgs e)
        {
            zoomIndex = -1;
            RedrawAll();
        }

        private void Clear_Click(object sender, RoutedEventArgs e)
        {
            exData.Clear(); eyData.Clear(); yawData.Clear(); pitchData.Clear();
            RedrawAll();
        }

        // ── Public API — called from MainWindow on the UI thread ──
        public void AddError(double ex, double ey)
        {
            if (frozen) return;
            double t = Now();
            Append(exData, new Sample(t, ex));
            Append(eyData, new Sample(t, ey));
            RedrawAll();
        }

        public void AddYaw(double yaw)
        {
            if (frozen) return;
            Append(yawData, new Sample(Now(), yaw));
        }

        public void AddPitch(double pitch)
        {
            if (frozen) return;
            Append(pitchData, new Sample(Now(), pitch));
        }

        // ── Drawing ─────────────────────────────────────────────
        private double DisplayNow() => frozen ? freezeTime : Now();

        private void RedrawAll()
        {
            // shared error (pixel) scale across both panels so they're comparable
            double tMin = DisplayNow() - WindowSeconds;
            double autoErr = ErrAxisMin;
            foreach (var s in exData) if (s.T >= tMin) autoErr = Math.Max(autoErr, Math.Abs(s.V));
            foreach (var s in eyData) if (s.T >= tMin) autoErr = Math.Max(autoErr, Math.Abs(s.V));
            double errScale = zoomIndex < 0 ? autoErr : ZoomPresets[zoomIndex];

            if (scaleLabel != null)
                scaleLabel.Text = zoomIndex < 0
                    ? $"Scale: AUTO (±{errScale:0} px)"
                    : $"Scale: ±{errScale:0} px";

            DrawPanel(topCanvas, exData, yawData, errScale, YawAxisDeg, "error_x", "yaw_angle");
            DrawPanel(bottomCanvas, eyData, pitchData, errScale, PitchAxisDeg, "error_y", "pitch_angle");
        }

        private void DrawPanel(Canvas canvas,
                               List<Sample> errSeries, List<Sample> angSeries,
                               double errScale, double angScale,
                               string errName, string angName)
        {
            canvas.Children.Clear();

            double w = canvas.ActualWidth;
            double h = canvas.ActualHeight;
            if (w < 10 || h < 10) return;

            double left = 46, right = 54, top = 26, bottom = 22;
            double plotW = w - left - right;
            double plotH = h - top - bottom;
            double midY = top + plotH / 2.0;

            double tNow = DisplayNow();
            double tMin = Math.Max(0, tNow - WindowSeconds);
            double tSpan = WindowSeconds;

            // ── horizontal gridlines + dual axis labels ──
            int gridLines = 4;
            for (int i = -gridLines; i <= gridLines; i++)
            {
                double frac = (double)i / gridLines;     // -1..+1
                double y = midY - frac * (plotH / 2.0);
                bool isZero = (i == 0);
                canvas.Children.Add(new Line
                {
                    X1 = left,
                    Y1 = y,
                    X2 = left + plotW,
                    Y2 = y,
                    Stroke = isZero ? ZeroBrush : GridBrush,
                    StrokeThickness = isZero ? 1.5 : 0.5
                });
                AddText(canvas, $"{frac * errScale:0}", 4, y - 8, ErrorBrush, 10);            // left = px
                AddText(canvas, $"{frac * angScale:0}", left + plotW + 6, y - 8, AngleBrush, 10); // right = deg
            }

            // ── vertical time gridlines every 5s ──
            for (double tg = Math.Ceiling(tMin / 5.0) * 5.0; tg <= tNow; tg += 5.0)
            {
                double x = left + (tg - tMin) / tSpan * plotW;
                canvas.Children.Add(new Line
                {
                    X1 = x,
                    Y1 = top,
                    X2 = x,
                    Y2 = top + plotH,
                    Stroke = GridBrush,
                    StrokeThickness = 0.5
                });
                AddText(canvas, $"{tg:0}s", x - 8, top + plotH + 4, Brushes.Gray, 9);
            }

            // ── traces ──
            DrawSeries(canvas, errSeries, errScale, left, plotW, midY, plotH, tMin, tSpan, ErrorBrush);
            DrawSeries(canvas, angSeries, angScale, left, plotW, midY, plotH, tMin, tSpan, AngleBrush);

            // ── header: title, live values, and the p2p amplitude readout ──
            string panelTitle = canvas.Tag as string ?? "";
            AddText(canvas, panelTitle, left + 2, 4, Brushes.White, 12, true);

            double curErr = errSeries.Count > 0 ? errSeries[errSeries.Count - 1].V : 0;
            double curAng = angSeries.Count > 0 ? angSeries[angSeries.Count - 1].V : 0;
            AddText(canvas, $"{errName}: {curErr:0}", left + 58, 4, ErrorBrush, 11);
            AddText(canvas, $"{angName}: {curAng:0.0}", left + 162, 4, AngleBrush, 11);

            double p2p = PeakToPeak(errSeries, AmplitudeWindowSec, tNow);
            AddText(canvas, $"osc(3s): {p2p:0} px", left + plotW - 96, 4, AmpBrush, 12, true);

            if (frozen)
                AddText(canvas, "❄ FROZEN", left + plotW - 96, 22, Brushes.OrangeRed, 10, true);
        }

        private void DrawSeries(Canvas canvas, List<Sample> series, double scale,
                                double left, double plotW, double midY, double plotH,
                                double tMin, double tSpan, Brush brush)
        {
            if (series.Count < 2 || scale <= 0) return;
            double halfH = plotH / 2.0;
            var pl = new Polyline { Stroke = brush, StrokeThickness = 1.5 };
            foreach (var s in series)
            {
                if (s.T < tMin) continue;
                double x = left + (s.T - tMin) / tSpan * plotW;
                double y = midY - (s.V / scale) * halfH;
                if (y < midY - halfH) y = midY - halfH;
                if (y > midY + halfH) y = midY + halfH;
                pl.Points.Add(new Point(x, y));
            }
            canvas.Children.Add(pl);
        }

        // peak-to-peak of a series over the last windowSec — the oscillation amplitude
        private double PeakToPeak(List<Sample> series, double windowSec, double tNow)
        {
            double cutoff = tNow - windowSec;
            double mn = double.MaxValue, mx = double.MinValue;
            foreach (var s in series)
                if (s.T >= cutoff) { if (s.V < mn) mn = s.V; if (s.V > mx) mx = s.V; }
            if (mx < mn) return 0;
            return mx - mn;
        }

        private void AddText(Canvas canvas, string text, double x, double y,
                             Brush brush, double size, bool bold = false)
        {
            var tb = new TextBlock
            {
                Text = text,
                Foreground = brush,
                FontSize = size,
                FontFamily = new FontFamily("Arial"),
                FontWeight = bold ? FontWeights.Bold : FontWeights.Normal
            };
            Canvas.SetLeft(tb, x);
            Canvas.SetTop(tb, y);
            canvas.Children.Add(tb);
        }

        // ── Helpers ─────────────────────────────────────────────
        private double Now() => (DateTime.Now - tStart).TotalSeconds;

        private void Append(List<Sample> list, Sample s)
        {
            list.Add(s);
            if (list.Count > HistoryLen) list.RemoveRange(0, list.Count - HistoryLen);
            double cutoff = Now() - WindowSeconds - 2.0;
            int drop = 0;
            while (drop < list.Count && list[drop].T < cutoff) drop++;
            if (drop > 0) list.RemoveRange(0, drop);
        }
    }
}