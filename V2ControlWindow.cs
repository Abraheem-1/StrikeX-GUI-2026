// V2ControlWindow.cs — StrikeX V2 control and status panel
//
// A standalone window that shows and controls everything the V2 system does.
// Built entirely in code, like ErrorPlotWindow, so adding it requires ONE new
// file and ONE button. No XAML edits, no changes to working code.
//
// WHY A SEPARATE WINDOW
// The existing MainWindow speaks the V1 topic contract, which V2 deliberately
// preserved — so it keeps working unchanged. Everything V2 added (target
// groups, the interlock chain, modes, ranging) has nowhere to go in that
// layout. Rather than risk a working GUI mid-build, this sits alongside it.
//
// SUBSCRIBES
//   /perception/targets    target groups with aim solutions
//   /engagement/status     mode, interlocks, blockers, selected target
//   /perception/status     camera, detector, tracker health
//   /turret/telemetry      firmware state, angles, servo health
//
// PUBLISHES
//   /system/mode           manual | semi_auto | full_auto
//   /target/select         operator's chosen group id
//   /fire/confirm          shot approval in semi-auto
//   /turret/arm            arm / disarm
//   /system/emergency_stop, /system/estop_reset
//   /perception/config     confidence and other live tuning
//
// USAGE — add to MainWindow.xaml.cs:
//
//     private V2ControlWindow v2Window;
//
//     private void OpenV2Panel_Click(object sender, RoutedEventArgs e)
//     {
//         if (v2Window == null)
//         {
//             v2Window = new V2ControlWindow(ros) { Owner = this };
//             v2Window.Closed += (s, ev) => v2Window = null;
//             v2Window.Show();
//         }
//         else v2Window.Activate();
//     }
//
// and one button in MainWindow.xaml next to the "Hata Grafiği" button:
//
//     <Button Content="V2 Panel" Click="OpenV2Panel_Click"
//             Background="{StaticResource ButtonGradient}"
//             Foreground="White" FontSize="12" Height="28"
//             Padding="10,0" BorderThickness="0"
//             VerticalAlignment="Center" Margin="8,0,0,0"/>

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json.Linq;

namespace HSS_GUI_Real_Data_with_ROS2
{
    public class V2ControlWindow : System.Windows.Window
    {
        private readonly RosBridgeClient ros;

        // ── Brushes. Colour carries meaning, matching the video overlay. ──
        private static readonly Brush Bg = new SolidColorBrush(Color.FromRgb(0x14, 0x16, 0x1A));
        private static readonly Brush PanelBg = new SolidColorBrush(Color.FromRgb(0x1A, 0x1B, 0x1F));
        private static readonly Brush BtnBg = new SolidColorBrush(Color.FromRgb(0x3A, 0x3D, 0x42));
        private static readonly Brush Stroke = new SolidColorBrush(Color.FromRgb(0x46, 0x49, 0x50));
        private static readonly Brush Ok = new SolidColorBrush(Color.FromRgb(0x4C, 0xAF, 0x50));
        private static readonly Brush Bad = new SolidColorBrush(Color.FromRgb(0xF4, 0x43, 0x36));
        private static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07));
        private static readonly Brush Enemy = new SolidColorBrush(Color.FromRgb(0xF5, 0x0A, 0x0A));
        private static readonly Brush Friend = new SolidColorBrush(Color.FromRgb(0x00, 0xA3, 0xE0));
        private static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA));

        // ── State panels ──
        private TextBlock modeText, stateText, armedText, estopText;
        private TextBlock fpsText, latencyText, servoText, linkText;
        private TextBlock shotsText, dwellText, cooldownText, lockText;
        private StackPanel interlockPanel, targetPanel;
        private TextBlock blockerSummary;
        private Slider confSlider;
        private TextBlock confLabel;
        private Button armButton, confirmButton;

        private int selectedGroupId = 0;
        private bool armed = false;
        private string currentMode = "manual";

        // Human-readable names for every interlock condition, in the order the
        // node reports them, so the operator reads a checklist rather than
        // snake_case identifiers.
        private static readonly (string Key, string Label)[] Interlocks =
        {
            ("mode_permits_fire",      "Mod ateşe izin veriyor"),
            ("firmware_armed",         "Sistem ARMED"),
            ("no_estop",               "Acil durdurma kapalı"),
            ("operator_confirmed",     "Operatör onayı"),
            ("target_is_enemy",        "Hedef düşman"),
            ("allegiance_stable",      "Dost/düşman kararlı"),
            ("has_balloon",            "Balon eşleşti"),
            ("turret_telemetry_fresh", "Taret telemetrisi güncel"),
            ("perception_fresh",       "Görüntü verisi güncel"),
            ("in_range_window",        "Menzil aralığında"),
            ("lock_settled",           "Kilit oturdu"),
            ("on_target",              "Nişan toleransında"),
            ("dwell_met",              "Bekleme süresi doldu"),
            ("not_already_firing",     "Atış devam etmiyor"),
            ("cooldown_elapsed",       "Atış arası süre doldu"),
        };

        public V2ControlWindow(RosBridgeClient rosClient)
        {
            ros = rosClient;

            Title = "StrikeX V2 — Kontrol ve Durum";
            Width = 1080;
            Height = 720;
            Background = Bg;

            Content = BuildLayout();

            ros.Subscribe("/engagement/status", OnEngagementStatus);
            ros.Subscribe("/perception/targets", OnTargets);
            ros.Subscribe("/perception/status", OnPerceptionStatus);
            ros.Subscribe("/turret/telemetry", OnTelemetry);
        }

        // ══ Layout ══════════════════════════════════════════════
        private UIElement BuildLayout()
        {
            var root = new Grid { Margin = new Thickness(10) };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var header = BuildHeader();
            Grid.SetRow(header, 0);
            Grid.SetColumnSpan(header, 2);
            root.Children.Add(header);

            var left = BuildLeftColumn();
            Grid.SetRow(left, 1);
            Grid.SetColumn(left, 0);
            root.Children.Add(left);

            var right = BuildRightColumn();
            Grid.SetRow(right, 1);
            Grid.SetColumn(right, 1);
            root.Children.Add(right);

            return root;
        }

        private UIElement BuildHeader()
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };

            wrap.Children.Add(Label("MOD:", Dim));
            wrap.Children.Add(modeText = Label("manual", Warn, 14, true));

            wrap.Children.Add(Label("   DURUM:", Dim));
            wrap.Children.Add(stateText = Label("—", Dim, 14, true));

            wrap.Children.Add(Label("   ARM:", Dim));
            wrap.Children.Add(armedText = Label("HAYIR", Dim, 14, true));

            wrap.Children.Add(Label("   E-STOP:", Dim));
            wrap.Children.Add(estopText = Label("—", Dim, 14, true));

            wrap.Children.Add(Label("   ATIŞ:", Dim));
            wrap.Children.Add(shotsText = Label("0", Ok, 14, true));

            return Panel(wrap, "Sistem");
        }

        private UIElement BuildLeftColumn()
        {
            var stack = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };

            // ── Mode selection. G3: the V1 radio buttons published nothing. ──
            var modeBox = new StackPanel();
            modeBox.Children.Add(Row(
                ModeButton("Manuel", "manual"),
                ModeButton("Yarı-Oto", "semi_auto"),
                ModeButton("Tam Oto", "full_auto")));
            stack.Children.Add(Panel(modeBox, "Çalışma Modu"));

            // ── Safety ──
            var safety = new StackPanel();
            armButton = MakeButton("ARM", (s, e) => ToggleArm());
            armButton.Background = BtnBg;
            confirmButton = MakeButton("ATEŞ ONAYI", (s, e) => Publish("/fire/confirm", Bool(true)));
            confirmButton.Background = new SolidColorBrush(Color.FromRgb(0x8B, 0x2A, 0x2A));
            safety.Children.Add(Row(armButton, confirmButton));
            safety.Children.Add(Row(
                MakeButton("ACİL DURDUR", (s, e) =>
                    Publish("/system/emergency_stop", Bool(true))),
                MakeButton("E-STOP SIFIRLA", (s, e) =>
                    Publish("/system/estop_reset", Bool(true)))));
            stack.Children.Add(Panel(safety, "Güvenlik"));

            // ── Detection confidence (feature V3) ──
            var conf = new StackPanel();
            confLabel = Label("Güven eşiği: 0.25", Dim, 12);
            conf.Children.Add(confLabel);
            confSlider = new Slider
            {
                Minimum = 0.05,
                Maximum = 0.95,
                Value = 0.25,
                TickFrequency = 0.05,
                IsSnapToTickEnabled = true,
                Margin = new Thickness(0, 4, 0, 0)
            };
            confSlider.ValueChanged += (s, e) =>
            {
                confLabel.Text = $"Güven eşiği: {confSlider.Value:0.00}";
            };
            // Publish on release only — dragging would flood the node.
            confSlider.PreviewMouseUp += (s, e) =>
            {
                var cfg = new JObject { ["confidence"] = Math.Round(confSlider.Value, 2) };
                Publish("/perception/config", StringMsg(cfg.ToString(Newtonsoft.Json.Formatting.None)));
            };
            conf.Children.Add(confSlider);
            stack.Children.Add(Panel(conf, "Algılama"));

            // ── Health ──
            var health = new StackPanel();
            health.Children.Add(fpsText = Label("FPS: —", Dim, 12));
            health.Children.Add(latencyText = Label("Gecikme: —", Dim, 12));
            health.Children.Add(servoText = Label("Servo: —", Dim, 12));
            health.Children.Add(linkText = Label("Bağlantı: —", Dim, 12));
            stack.Children.Add(Panel(health, "Sağlık"));

            // ── Engagement timers ──
            var timers = new StackPanel();
            timers.Children.Add(lockText = Label("Kilit: —", Dim, 12));
            timers.Children.Add(dwellText = Label("Bekleme: —", Dim, 12));
            timers.Children.Add(cooldownText = Label("Soğuma: —", Dim, 12));
            stack.Children.Add(Panel(timers, "Angajman"));

            return new ScrollViewer
            {
                Content = stack,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
        }

        private UIElement BuildRightColumn()
        {
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            targetPanel = new StackPanel();
            var targets = Panel(new ScrollViewer
            {
                Content = targetPanel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            }, "Hedefler");
            Grid.SetRow(targets, 0);
            grid.Children.Add(targets);

            var lower = new StackPanel();
            blockerSummary = Label("—", Warn, 12);
            blockerSummary.TextWrapping = TextWrapping.Wrap;
            lower.Children.Add(blockerSummary);
            interlockPanel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            lower.Children.Add(interlockPanel);

            var interlocks = Panel(new ScrollViewer
            {
                Content = lower,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            }, "Ateş Şartları");
            Grid.SetRow(interlocks, 1);
            grid.Children.Add(interlocks);

            return grid;
        }

        // ══ ROS callbacks ═══════════════════════════════════════
        private void OnEngagementStatus(JObject msg)
        {
            var payload = Inner(msg);
            if (payload == null) return;

            Dispatcher.Invoke(() =>
            {
                currentMode = Str(payload["mode"], "manual");
                modeText.Text = ModeLabel(currentMode);
                modeText.Foreground = currentMode == "full_auto" ? Bad
                    : currentMode == "semi_auto" ? Warn : Dim;

                armed = Bln(payload["armed"]);
                armedText.Text = armed ? "EVET" : "HAYIR";
                armedText.Foreground = armed ? Bad : Ok;
                armButton.Content = armed ? "DISARM" : "ARM";

                bool estop = Bln(payload["estop"]);
                estopText.Text = estop ? "AKTİF" : "kapalı";
                estopText.Foreground = estop ? Bad : Ok;

                shotsText.Text = Str(payload["shots_fired"], "0");
                dwellText.Text = $"Bekleme: {Str(payload["dwell_s"], "0")} s";
                cooldownText.Text = $"Soğuma: {Str(payload["cooldown_s"], "0")} s";

                var sel = payload["selector"] as JObject;
                if (sel != null)
                {
                    bool settled = Bln(sel["lock_settled"]);
                    lockText.Text = $"Kilit: G{Str(sel["current_group_id"], "—")}  " +
                                    $"{Str(sel["lock_age_s"], "0")} s" +
                                    (settled ? "  (oturdu)" : "");
                    lockText.Foreground = settled ? Ok : Dim;
                }

                UpdateInterlocks(payload);
            });
        }

        private void UpdateInterlocks(JObject payload)
        {
            // The node publishes only the FAILING conditions, which keeps the
            // message small. Anything not listed is satisfied.
            var blockers = new HashSet<string>();
            if (payload["blockers"] is JArray arr)
                foreach (var b in arr) blockers.Add(b.ToString());

            string text = Str(payload["blocker_text"], "");
            blockerSummary.Text = blockers.Count == 0
                ? "✔ Tüm şartlar sağlandı — ateşe hazır"
                : text;
            blockerSummary.Foreground = blockers.Count == 0 ? Ok : Warn;

            // In manual mode the node returns early and evaluates nothing
            // beyond the mode check, so the remaining conditions are UNKNOWN,
            // not satisfied. Showing them green would be a lie.
            bool evaluated = currentMode != "manual";

            interlockPanel.Children.Clear();
            foreach (var (key, label) in Interlocks)
            {
                bool blocked = blockers.Contains(key);
                bool unknown = !evaluated && key != "mode_permits_fire";
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 1, 0, 1)
                };
                row.Children.Add(new TextBlock
                {
                    Text = unknown ? "—" : (blocked ? "✘" : "✔"),
                    Foreground = unknown ? Dim : (blocked ? Bad : Ok),
                    FontFamily = new FontFamily("Arial"),
                    FontSize = 13,
                    FontWeight = FontWeights.Bold,
                    Width = 20
                });
                row.Children.Add(new TextBlock
                {
                    Text = label,
                    Foreground = unknown ? Stroke : (blocked ? Bad : Dim),
                    FontFamily = new FontFamily("Arial"),
                    FontSize = 12
                });
                interlockPanel.Children.Add(row);
            }
        }

        private void OnTargets(JObject msg)
        {
            var payload = Inner(msg);
            if (payload == null) return;

            Dispatcher.Invoke(() =>
            {
                latencyText.Text = $"Gecikme: {Str(payload["latency_ms"], "—")} ms";

                targetPanel.Children.Clear();
                var groups = payload["groups"] as JArray;
                if (groups == null || groups.Count == 0)
                {
                    targetPanel.Children.Add(Label("Hedef yok", Dim, 12));
                    return;
                }

                foreach (var g in groups.OfType<JObject>())
                    targetPanel.Children.Add(BuildTargetRow(g));
            });
        }

        private UIElement BuildTargetRow(JObject g)
        {
            int gid = Int(g["group_id"]);
            string allegiance = Str(g["allegiance"], "");
            bool engageable = Bln(g["engageable"]);
            bool stable = Bln(g["allegiance_stable"]);
            bool hasBalloon = Bln(g["has_balloon"]);
            bool isSelected = gid == selectedGroupId;

            Brush accent = allegiance == "dost" ? Friend
                         : !stable ? Warn
                         : Enemy;

            var border = new Border
            {
                Background = isSelected
                    ? new SolidColorBrush(Color.FromRgb(0x2A, 0x35, 0x58))
                    : new SolidColorBrush(Color.FromRgb(0x22, 0x24, 0x28)),
                BorderBrush = isSelected ? Ok : Stroke,
                BorderThickness = new Thickness(isSelected ? 2 : 1),
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0, 0, 0, 4),
                Padding = new Thickness(8, 5, 8, 5)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel();

            var title = new StackPanel { Orientation = Orientation.Horizontal };
            title.Children.Add(new TextBlock
            {
                Text = $"G{gid}",
                Foreground = accent,
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                FontFamily = new FontFamily("Arial"),
                Width = 42
            });
            title.Children.Add(new TextBlock
            {
                Text = FamilyLabel(Str(g["family"], "")),
                Foreground = accent,
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                FontFamily = new FontFamily("Arial")
            });
            title.Children.Add(new TextBlock
            {
                Text = allegiance == "dost" ? "  DOST" : "  DÜŞMAN",
                Foreground = accent,
                FontSize = 12,
                FontFamily = new FontFamily("Arial"),
                VerticalAlignment = VerticalAlignment.Center
            });
            if (!stable)
                title.Children.Add(new TextBlock
                {
                    Text = "  [belirsiz]",
                    Foreground = Warn,
                    FontSize = 11,
                    FontFamily = new FontFamily("Arial"),
                    VerticalAlignment = VerticalAlignment.Center
                });
            info.Children.Add(title);

            string range = Str(g["distance_m"], "0");
            string src = Str(g["range_source"], "");
            string err = g["angular_error_deg"] != null && g["angular_error_deg"].Type != JTokenType.Null
                ? $"{Str(g["angular_error_deg"], "—")}°"
                : "—";

            info.Children.Add(new TextBlock
            {
                Text = $"Menzil {range} m ({src})   Nişan hatası {err}   " +
                       $"Güven {Str(g["confidence"], "—")}",
                Foreground = Dim,
                FontSize = 11,
                FontFamily = new FontFamily("Arial"),
                Margin = new Thickness(0, 2, 0, 0)
            });

            info.Children.Add(new TextBlock
            {
                Text = hasBalloon
                    ? $"Balon eşleşti (iz {Str(g["balloon_track_id"], "—")})"
                    : "BALON YOK — nişan noktası belirsiz",
                Foreground = hasBalloon ? Ok : Bad,
                FontSize = 11,
                FontFamily = new FontFamily("Arial")
            });

            Grid.SetColumn(info, 0);
            grid.Children.Add(info);

            var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(new TextBlock
            {
                Text = engageable ? "ANGAJE EDİLEBİLİR" : "angaje edilemez",
                Foreground = engageable ? Ok : Dim,
                FontSize = 10,
                FontFamily = new FontFamily("Arial"),
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var pick = MakeButton(isSelected ? "SEÇİLİ" : "Seç", (s, e) => SelectGroup(gid));
            pick.Width = 80;
            pick.Background = isSelected ? new SolidColorBrush(Color.FromRgb(0x2A, 0x5A, 0x2A)) : BtnBg;
            right.Children.Add(pick);

            Grid.SetColumn(right, 1);
            grid.Children.Add(right);

            border.Child = grid;
            return border;
        }

        private void OnPerceptionStatus(JObject msg)
        {
            var payload = Inner(msg);
            if (payload == null) return;

            Dispatcher.Invoke(() =>
            {
                var cam = payload["camera"] as JObject;
                string capture = cam != null ? Str(cam["capture_fps"], "—") : "—";
                fpsText.Text = $"FPS: yakalama {capture} / işleme " +
                               $"{Str(payload["process_fps"], "—")}  " +
                               $"({Str(payload["cycle_ms"], "—")} ms)";

                var det = payload["detector"] as JObject;
                if (det != null)
                {
                    double c = Dbl(det["confidence"], 0.25);
                    // Only follow the node if the operator isn't mid-drag.
                    if (!confSlider.IsMouseCaptureWithin
                        && Math.Abs(c - confSlider.Value) > 0.001)
                    {
                        confSlider.Value = c;
                        confLabel.Text = $"Güven eşiği: {c:0.00}";
                    }
                }
            });
        }

        private void OnTelemetry(JObject msg)
        {
            var payload = Inner(msg);
            if (payload == null) return;

            Dispatcher.Invoke(() =>
            {
                string state = Str(payload["state"], "—");
                stateText.Text = state;
                stateText.Foreground = state == "ESTOP" ? Bad
                                     : state == "ARMED" ? Warn : Ok;

                // Per-axis servo health. A single "bus OK" flag once let a
                // working yaw mask a dead pitch, so both are shown.
                bool yawOk = Bln(payload["yaw_bus"], true);
                bool pitOk = Bln(payload["pit_bus"], true);
                servoText.Text = (yawOk && pitOk)
                    ? $"Servo: yaw ✔  pitch ✔   {Str(payload["volt"], "—")} V"
                    : $"Servo: yaw {(yawOk ? "✔" : "✘")}  pitch {(pitOk ? "✔" : "✘")}  " +
                      $"hata {Str(payload["yaw_err"], "0")}/{Str(payload["pit_err"], "0")}";
                servoText.Foreground = (yawOk && pitOk) ? Dim : Bad;

                bool wd = Bln(payload["wd_trip"]);
                linkText.Text = $"Bağlantı: komut yaşı {Str(payload["cmd_age"], "—")} ms" +
                                (wd ? "   WATCHDOG TETİKLENDİ" : "");
                linkText.Foreground = wd ? Bad : Dim;
            });
        }

        // ══ Actions ═════════════════════════════════════════════
        private void SetMode(string mode)
        {
            // Full auto fires without confirmation, so it is confirmed once here.
            if (mode == "full_auto")
            {
                var answer = System.Windows.MessageBox.Show(
                    "TAM OTOMATİK mod, operatör onayı olmadan ateş eder.\n\n" +
                    "Devam edilsin mi?",
                    "Tam Otomatik Mod",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes) return;
            }
            Publish("/system/mode", StringMsg(mode));
        }

        private void ToggleArm()
        {
            Publish("/turret/arm", Bool(!armed));
        }

        private void SelectGroup(int gid)
        {
            selectedGroupId = (selectedGroupId == gid) ? 0 : gid;
            var msg = new JObject { ["data"] = selectedGroupId };
            ros.Publish("/target/select", msg);
        }

        // ══ Helpers ═════════════════════════════════════════════
        private void Publish(string topic, JObject msg) => ros.Publish(topic, msg);

        private static JObject Bool(bool v) => new JObject { ["data"] = v };
        private static JObject StringMsg(string v) => new JObject { ["data"] = v };

        /// std_msgs/String carries JSON as a string, so it needs a second parse.
        private static JObject Inner(JObject msg)
        {
            try
            {
                string raw = msg?["data"]?.ToString();
                return string.IsNullOrEmpty(raw) ? null : JObject.Parse(raw);
            }
            catch { return null; }
        }

        private static string Str(JToken t, string fallback) =>
            (t == null || t.Type == JTokenType.Null) ? fallback : t.ToString();

        private static bool Bln(JToken t, bool fallback = false) =>
            (t == null || t.Type == JTokenType.Null) ? fallback : t.ToObject<bool>();

        private static int Int(JToken t) =>
            (t == null || t.Type == JTokenType.Null) ? 0 : t.ToObject<int>();

        private static double Dbl(JToken t, double fallback) =>
            (t == null || t.Type == JTokenType.Null) ? fallback : t.ToObject<double>();

        private static string ModeLabel(string m) => m switch
        {
            "semi_auto" => "YARI OTOMATİK",
            "full_auto" => "TAM OTOMATİK",
            _ => "MANUEL"
        };

        // Şartname vocabulary, not the model's internal class names.
        private static string FamilyLabel(string f) => f switch
        {
            "f16" => "Savaş Uçağı",
            "roket" => "Balistik Füze",
            "helikopter" => "Helikopter",
            "drone" => "Mini/Mikro İHA",
            "balon" => "Balon",
            _ => f
        };

        private Button ModeButton(string label, string mode)
        {
            var b = MakeButton(label, (s, e) => SetMode(mode));
            b.Width = 96;
            return b;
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
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 6),
                MinWidth = 80
            };
            b.Click += handler;
            return b;
        }

        private static TextBlock Label(string text, Brush brush,
                                       double size = 12, bool bold = false)
        {
            return new TextBlock
            {
                Text = text,
                Foreground = brush,
                FontFamily = new FontFamily("Arial"),
                FontSize = size,
                FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 4, 1)
            };
        }

        private static UIElement Row(params UIElement[] items)
        {
            var p = new WrapPanel();
            foreach (var i in items) p.Children.Add(i);
            return p;
        }

        private static Border Panel(UIElement content, string title)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = title,
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Arial"),
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 6)
            });
            stack.Children.Add(content);

            return new Border
            {
                Background = PanelBg,
                BorderBrush = Stroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(10),
                Child = stack
            };
        }
    }
}
