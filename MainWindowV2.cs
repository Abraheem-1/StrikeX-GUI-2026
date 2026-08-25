// MainWindowV2.cs — StrikeX V2 operator surface
//
// A partial class extension of MainWindow. Everything V2 added -- target
// groups, the fifteen fire interlocks, per-axis telemetry, the three config
// topics, calibration and missions -- is built here in C# and dropped into
// named host containers declared in MainWindow.xaml.
//
// WHY IN CODE RATHER THAN XAML
// MainWindow.xaml is laid out with absolute margins and overlapping RowSpans.
// Adding a dozen panels to it by hand invites silent layout damage. The XAML
// declares empty hosts; this file fills them. One new file, a few hook lines.
//
// SUBSCRIBES (all std_msgs/String carrying JSON as a string -- two parses)
//   /perception/targets    target groups with aim solutions, ~29 Hz
//   /engagement/status     mode, interlocks, blockers, selected target, 5 Hz
//   /perception/status     camera, detector, tracker, ranger, aim health, 2 Hz
//   /turret/telemetry      firmware state, angles, per-axis servo health, 10 Hz
//   /turret/config_echo    firmware's live geometry, on change
//
// PUBLISHES
//   /system/mode           (in MainWindow.xaml.cs)
//   /target/select         Int32 group id, 0 clears
//   /fire/confirm          Bool, semi-auto shot approval
//   /turret/arm            Bool
//   /system/estop_reset    Bool
//   /perception/config     String, JSON
//   /engagement/config     String, JSON
//   /turret/config         String, JSON
//
// RULES OBSERVED THROUGHOUT
//   1. No topic, field or value appears here that is not in the contract.
//   2. Numbers go into a JObject as NUMBERS. Never string interpolation --
//      on a Turkish Windows $"{0.42}" produces "0,42" and the node rejects it.
//   3. Sliders publish on RELEASE, never on every ValueChanged.
//   4. Sliders initialise from the backend echo, not from these defaults.
//   5. Anything that moves the turret or fires reports failure LOUDLY.
//   6. An interlock that was never evaluated renders as a dash, never a tick.

#nullable disable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HSS_GUI_Real_Data_with_ROS2
{
    public partial class MainWindow
    {
        // ══════════════════════════════════════════════════════════════════
        //  Brushes. Colour carries meaning and matches the video overlay.
        // ══════════════════════════════════════════════════════════════════
        private static readonly Brush BrOk     = new SolidColorBrush(Color.FromRgb(0x4C, 0xAF, 0x50));
        private static readonly Brush BrBad    = new SolidColorBrush(Color.FromRgb(0xF4, 0x43, 0x36));
        private static readonly Brush BrWarn   = new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07));
        private static readonly Brush BrEnemy  = new SolidColorBrush(Color.FromRgb(0xF5, 0x0A, 0x0A));
        private static readonly Brush BrFriend = new SolidColorBrush(Color.FromRgb(0x00, 0xA3, 0xE0));
        private static readonly Brush BrDim    = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA));
        private static readonly Brush BrFaint  = new SolidColorBrush(Color.FromRgb(0x66, 0x6A, 0x70));
        private static readonly Brush BrBtn    = new SolidColorBrush(Color.FromRgb(0x3A, 0x3D, 0x42));
        private static readonly Brush BrStroke = new SolidColorBrush(Color.FromRgb(0x46, 0x49, 0x50));
        private static readonly Brush BrRowBg  = new SolidColorBrush(Color.FromRgb(0x22, 0x24, 0x28));
        private static readonly Brush BrRowSel = new SolidColorBrush(Color.FromRgb(0x2A, 0x35, 0x58));
        private static readonly FontFamily FF  = new FontFamily("Arial");

        // ══════════════════════════════════════════════════════════════════
        //  The fifteen fire interlocks, in the order the engagement node
        //  reports them, with the operator-facing Turkish label for each.
        // ══════════════════════════════════════════════════════════════════
        private static readonly (string Key, string Label)[] InterlockTable =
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

        // ══════════════════════════════════════════════════════════════════
        //  Live state mirrored from the backend
        // ══════════════════════════════════════════════════════════════════
        private int v2SelectedGroupId = 0;
        private bool v2Armed = false;

        // Raw telemetry for the gear calibration. yaw_turret / pit_deg are the
        // firmware's COMPUTED angle (gear ratio applied); yaw_enc / pit_enc are
        // what the absolute encoder actually MEASURED. If the ratio is right
        // they move together, and their disagreement is the correction.
        private double calYawTurret, calPitDeg, calYawEnc, calPitEnc;
        private double calStartYawT, calStartPitT, calStartYawE, calStartPitE;
        private bool calStartCaptured = false;
        private double calNewYawGear, calNewPitchGear;
        private bool calResultValid = false;
        private TextBlock calStatus;
        private bool v2Estop = false;
        private string v2BackendMode = "manual";
        private bool v2HasTarget = false;

        // ══════════════════════════════════════════════════════════════════
        //  UI references created by the builders below
        // ══════════════════════════════════════════════════════════════════
        private Border armedBanner;
        private TextBlock armedBannerText;
        private Button armButton, confirmButton, estopResetButton;
        private TextBlock lockText, dwellText, cooldownText, blockerSummary;
        private StackPanel targetPanel;
        private Grid interlockGrid;
        private readonly Dictionary<string, TextBlock> interlockMarks = new();
        private readonly Dictionary<string, TextBlock> interlockLabels = new();
        private readonly Dictionary<string, TextBlock> teleValues = new();
        private TextBlock teleServoText, teleLinkText, teleAgeText;

        private ComboBox priorityModeCombo;
        private ComboBox aimPointCombo;
        private bool suppressAimPoint = false;
        private CheckBox orphanBalloonCheck;
        private CheckBox agnosticNmsCheck;
        private CheckBox requireRangeCheck;
        private readonly Dictionary<string, TextBox> threatRankBoxes = new();
        private readonly Dictionary<string, TextBox> calibBoxes = new();
        private ComboBox missionCombo;
        private TextBlock missionStatus;
        private TextBlock turretEchoNote;
        private Button turretUnlockButton;
        private CheckBox torqueCheck;
        private bool suppressTorque = false;
        private bool turretEchoReceived = false;

        private bool suppressPriorityMode = false;
        private bool suppressRequireRange = false;

        // ══════════════════════════════════════════════════════════════════
        //  Tuning rows. Declared as data so the builders, the echo handlers
        //  and the mission save/load can all iterate the same definitions.
        // ══════════════════════════════════════════════════════════════════
        private class TuneRow
        {
            public string Key;
            public string Display;
            public Slider Slider;
            public TextBlock ValueLabel;
            public string Fmt;
            public bool IsInt;
            public string Topic;
        }

        private readonly List<TuneRow> perceptionTunes = new();
        private readonly List<TuneRow> engagementTunes = new();
        private readonly List<TuneRow> turretTunes = new();

        // Key, label, min, max, default, format, integer?, tooltip
        private static readonly (string K, string L, double Min, double Max, double Def, string F, bool I, string T)[] PerceptionDefs =
        {
            ("confidence",              "Güven eşiği",              0.01,  0.99,  0.25, "0.00",  false, "Dedektör güven alt sınırı"),
            ("nms_iou",                 "NMS IoU",                  0.10,  0.90,  0.45, "0.00",  false, "Örtüşen kutuların bastırma eşiği"),
            ("lost_timeout_s",          "Hedef kaybı zaman aşımı",  0.10,  3.00,  0.50, "0.00",  false, "İz kaç saniye görünmezse düşürülür"),
            ("confirm_hits",            "Onay isabeti",             1,     10,    3,    "0",     true,  "Bir iz kaç kare sonra onaylanır"),
            ("gate_fraction",           "Eşleme kapısı (oran)",     0.02,  0.40,  0.08, "0.000", false, "İz eşleme yarıçapı, görüntü genişliğinin oranı"),
            ("link_grace_s",            "Bağ toleransı",            0.00,  3.00,  0.50, "0.00",  false, "Uçak-balon bağı kopmadan önceki süre"),
            ("balloon_size_m",          "Balon çapı (m)",           0.08,  0.30,  0.14, "0.000", false, "Menzil hesabında kullanılan gerçek çap"),
            ("max_step_deg",            "Azami adım (derece)",      1.00,  45.00, 15.00,"0.0",   false, "Tek karede izin verilen en büyük açı sicramasi"),
            ("lead_time_s",             "Öngörü süresi (s)",        0.00,  0.30,  0.00, "0.000", false, "Hareketli hedef icin ileri tahmin. 0 = kapali, 0.06 iyi baslangic"),
            ("max_horizontal_fraction", "Azami yatay kayma",        0.02,  0.50,  0.06, "0.000", false, "Uçak ile balon arasındaki azami yatay fark"),
            ("max_vertical_ratio",      "Azami dikey oran",         0.50,  10.00, 3.00, "0.0",   false, "Balonun uçağın ne kadar altında olabileceği"),
        };

        private static readonly (string K, string L, double Min, double Max, double Def, string F, bool I, string T)[] EngagementDefs =
        {
            ("min_range_m",             "Asgari menzil (m)",        0.50,  10.00, 1.00, "0.0",  false, "Bu mesafenin altında ateş engellenir"),
            ("max_range_m",             "Azami menzil (m)",         5.00,  30.00, 18.00,"0.0",  false, "Bu mesafenin üstünde ateş engellenir"),
            ("aim_tolerance_deg",       "Nişan toleransı — ATEŞ",   0.10,  5.00,  0.80, "0.00", false, "ATEŞ KAPISI. Firmware ATOL ile karistirmayin"),
            ("dwell_s",                 "Bekleme süresi (s)",       0.00,  3.00,  0.30, "0.00", false, "Nişanda ne kadar kalınmalı"),
            ("cooldown_s",              "Atış arası süre (s)",      0.00,  5.00,  1.00, "0.00", false, "İki atış arasındaki asgari süre"),
            ("min_lock_s",              "Asgari kilit süresi (s)",  0.00,  3.00,  0.30, "0.00", false, "Kilidin oturmuş sayılması için gereken süre"),aww
            ("lock_grace_s",            "Kilit toleransı (s)",      0.00,  3.00,  0.50, "0.00", false, "Hedef kaybolduğunda kilidin korunma süresi"),
            ("switch_margin_fraction",  "Hedef değiştirme payı",    0.00,  1.00,  0.20, "0.00", false, "Yeni hedefin ne kadar iyi olması gerekir"),
            ("turret_stale_s",          "Taret verisi bayatlama",   0.10,  5.00,  1.00, "0.00", false, "Telemetri bu süreden eskiyse ateş engellenir"),
            ("perception_stale_s",      "Görüntü verisi bayatlama", 0.10,  5.00,  0.50, "0.00", false, "Algı bu süreden eskiyse ateş engellenir"),
            ("w_slew",                  "Ağırlık: dönüş",           0.00,  1.00,  0.30, "0.00", false, "Öncelik modu 'cost' iken kullanılır"),
            ("w_range",                 "Ağırlık: menzil",          0.00,  1.00,  0.50, "0.00", false, "Öncelik modu 'cost' iken kullanılır"),
            ("w_threat",                "Ağırlık: tehdit",          0.00,  1.00,  0.20, "0.00", false, "Öncelik modu 'cost' iken kullanılır"),
        };

        // Ranges and defaults verified against strikeX_esp32_servo.ino and the
        // bridge's own config dict. The firmware silently constrain()s most of
        // these, but protocol.py raises -- and a raised ValueError inside
        // connect() is caught as a CONNECTION failure, which drops the serial
        // link and retries forever. A wrong number here does not just get
        // clamped; it takes the turret offline.
        private static readonly (string K, string L, double Min, double Max, double Def, string F, bool I, string T)[] TurretDefs =
        {

            // SERVO SLEW RATE. How fast the servo travels TO a target. With
            // small jog steps it arrives long before the next tick, so raising
            // this has little visible effect on jogging -- it governs how fast
            // the turret moves on an autonomous AIM command.
            // Manual jog speed. Pitch needs a LOWER number than yaw for the
            // same felt speed: yaw gear 4.33 vs pitch 3.0 means the same step
            // moves pitch about 1.4x further in real angle.
            // Ranges are deliberately narrower than what protocol.py allows.
            // Pitch above ~25 drives the axis into its own limits hard enough
            // to damage it, so the slider cannot reach there at all. The
            // firmware minimum is 1: protocol.py rejects 0 and the whole
            // config push would be rolled back.
            ("yaw_step",          "Yaw jog hızı",             1,    100,  11,   "0",    true,  "Manuel jog adimi. Azami 100"),
            ("pitch_step",        "Pitch jog hızı",           1,    25,   3,    "0",    true,  "Manuel jog adimi. 25 ustu ekseni zorlar, sinir kasitli"),
            ("yaw_vmax",          "Yaw servo hızı (0 = azami)",   0, 4095, 0,   "0",    true,  "ST3025 hiz kaydi, yaw. Otonom AIM hareketini etkiler. Firmware 0..4095"),
            ("pitch_vmax",        "Pitch servo hızı (0 = azami)", 0, 4095, 0,   "0",    true,  "ST3025 hiz kaydi, pitch. Otonom AIM hareketini etkiler. Firmware 0..4095"),
            ("accel",             "İvme",                     0,    254,  230,  "0",    true,  "Servo ivme kaydi. Firmware 0..254"),
            ("margin",            "Öncülük sınırı",           20,   4000, 750,  "0",    true,  "Komut ile gercek aci arasindaki azami fark. Firmware 20..4000"),
            ("aim_tolerance_deg", "Nişan toleransı — ATOL",   0.10, 45.00,0.50, "0.00", false, "FIRMWARE ATOL, 0..45 derece. Angajman ates kapisi DEGILDIR"),
            ("watchdog_ms",       "Watchdog (ms)",            0,    10000,500,  "0",    true,  "Komut gelmezse hareketi durdurma suresi. 0 = kapali, sadece tezgah"),
            ("yaw_gear",          "Yaw dişli oranı",          0.10, 100.0,4.33, "0.00", false, "Acik madde V4: 6:1 ve 4.33 celiskisi cozulmedi"),
            ("pitch_gear",        "Pitch dişli oranı",        0.10, 100.0,3.00, "0.00", false, "Pitch ekseni disli orani"),
            ("yaw_min_deg",       "Yaw alt sınır (derece)",  -180,  0,   -180,  "0.0",  false, "Yazilimsal eksen siniri. min < max olmali"),
            ("yaw_max_deg",       "Yaw üst sınır (derece)",   0,    180,  180,  "0.0",  false, "Yazilimsal eksen siniri. min < max olmali"),
            ("pitch_min_deg",     "Pitch alt sınır (derece)",-90,   0,   -15,   "0.0",  false, "Yazilimsal eksen siniri. min < max olmali"),
            ("pitch_max_deg",     "Pitch üst sınır (derece)", 0,    90,   55,   "0.0",  false, "Yazilimsal eksen siniri. min < max olmali"),
            ("rest_angle",        "Tetik dinlenme açısı",     0,    180,  90,   "0.0",  false, "Tetik servosunun bosta durdugu aci"),
            ("fire_angle",        "Tetik ateş açısı",         0,    180,  100,  "0.0",  false, "Tetik servosunun cektigi aci"),
        };

        // Telemetry fields shown in the Telemetri tab.
        private static readonly (string K, string L)[] TelemetryDefs =
        {
            ("state",      "Firmware durumu"),
            ("armed",      "ARMED"),
            ("estop",      "Acil durdurma"),
            ("firing",     "Atış yapıyor"),
            ("yaw_turret", "Yaw açısı (derece)"),
            ("pit_deg",    "Pitch açısı (derece)"),
            ("yaw_enc",    "Yaw enkoder"),
            ("pit_enc",    "Pitch enkoder"),
            ("yaw_mag",    "Yaw mıknatıs"),
            ("pit_mag",    "Pitch mıknatıs"),
            ("aim",        "Nişan etkin"),
            ("aim_yaw",    "Hedef yaw"),
            ("aim_pit",    "Hedef pitch"),
            ("ontarget",   "Nişanda"),
            ("settled",    "Oturdu"),
            ("yaw_load",   "Yaw yük"),
            ("pit_load",   "Pitch yük"),
            ("volt",       "Gerilim (V)"),
            ("yaw_temp",   "Yaw sıcaklık"),
            ("pit_temp",   "Pitch sıcaklık"),
            ("yaw_err",    "Yaw hata sayısı"),
            ("pit_err",    "Pitch hata sayısı"),
            ("cmd_age",    "Komut yaşı (ms)"),
            ("wd_trip",    "Watchdog tetiklendi"),
        };

        // Firmware config echo key -> the /turret/config key it corresponds to.
        // The firmware uses short names; the config topic uses long ones.
        private static readonly Dictionary<string, string> ConfigEchoMap = new()
        {
            { "ygear",  "yaw_gear" },
            { "pgear",  "pitch_gear" },
            { "yaw_min","yaw_min_deg" },
            { "yaw_max","yaw_max_deg" },
            { "pit_min","pitch_min_deg" },
            { "pit_max","pitch_max_deg" },
            { "atol",   "aim_tolerance_deg" },
            { "wdog",   "watchdog_ms" },
            // yvmax/pvmax deliberately NOT echoed into the sliders. The bridge
            // rewrites them live for aim gain scheduling, so the echo reports
            // the current BAND, not the operator's baseline. Letting it drive
            // the sliders would make them jump while tracking and would
            // overwrite the tuned value.
            // protocol.py CONFIG_FIELDS echoes these as yaw_step / pit_step,
            // but the bridge's config dict calls them yaw_step / pitch_step.
            // Same split as pit_min -> pitch_min_deg.
            { "yaw_step", "yaw_step" },
            { "pit_step", "pitch_step" },
            { "acc",    "accel" },
            { "margin", "margin" },
            { "rest_a", "rest_angle" },
            { "fire_a", "fire_angle" },
        };

        // ══════════════════════════════════════════════════════════════════
        //  Entry point. Called from the MainWindow constructor.
        // ══════════════════════════════════════════════════════════════════
        private void BuildV2Panels()
        {
            BuildSafetyStrip();
            BuildTargetsPanel();
            BuildInterlockPanel();
            BuildTelemetryPanel();
            var perceptionNote = BuildTuneGroup(
                           PerceptionTuningHost, PerceptionDefs, perceptionTunes,
                           "/perception/config",
                           "Algılama ayarları. Kaydırıcı bırakıldığında yayınlanır.");

            if (perceptionNote.Parent is StackPanel perceptionStack)
            {
                perceptionStack.Children.Insert(1, SectionHead("Nişan noktası"));

                aimPointCombo = new ComboBox
                {
                    Margin = new Thickness(0, 2, 0, 2),
                    FontFamily = FF,
                    FontSize = 12
                };
                aimPointCombo.Items.Add("auto");
                aimPointCombo.Items.Add("balloon");
                aimPointCombo.Items.Add("aircraft");
                aimPointCombo.SelectedIndex = 0;
                aimPointCombo.SelectionChanged += (s, e) =>
                {
                    if (suppressAimPoint) return;
                    var v = aimPointCombo.SelectedItem as string;
                    if (string.IsNullOrEmpty(v)) return;
                    PublishConfigKey("/perception/config", "aim_point", v,
                                     "Nişan noktası");
                    if (v == "aircraft")
                        LogMessage("WARNING",
                            "Nişan noktası UÇAK — maketin gövdesine nişan alınır, " +
                            "balona değil. Yalnızca test için.");
                };
                perceptionStack.Children.Insert(2, aimPointCombo);

                var aimNote = Txt("auto: balon varsa balon, yoksa uçak.  " +
                                  "balloon: yalnızca balon.  " +
                                  "aircraft: her zaman uçak — TEST.",
                                  BrFaint, 10);
                aimNote.TextWrapping = TextWrapping.Wrap;
                aimNote.Margin = new Thickness(0, 0, 0, 8);
                perceptionStack.Children.Insert(3, aimNote);

                orphanBalloonCheck = new CheckBox
                {
                    Content = "Sahipsiz balonları hedef olarak izle (TEST)",
                    Foreground = Brushes.White,
                    FontFamily = FF,
                    FontSize = 12,
                    IsChecked = false,
                    Margin = new Thickness(0, 0, 0, 2)
                };
                orphanBalloonCheck.Checked += (s, e) => PublishOrphanBalloons();
                orphanBalloonCheck.Unchecked += (s, e) => PublishOrphanBalloons();
                perceptionStack.Children.Insert(4, orphanBalloonCheck);

                var orphanNote = Txt("Uçağa bağlı olmayan balonlar da hedef " +
                                     "listesinde görünür. ANGAJE EDİLEMEZ: " +
                                     "balon rengi dost/düşman bilgisi taşımaz, " +
                                     "uçak olmadan kimlik yoktur. Sadece takip " +
                                     "testi için.", BrWarn, 10);
                orphanNote.TextWrapping = TextWrapping.Wrap;
                orphanNote.Margin = new Thickness(0, 0, 0, 8);
                perceptionStack.Children.Insert(5, orphanNote);

                agnosticNmsCheck = new CheckBox
                {
                    Content = "Sınıftan bağımsız NMS",
                    Foreground = Brushes.White,
                    FontFamily = FF,
                    FontSize = 12,
                    IsChecked = false,
                    Margin = new Thickness(0, 6, 0, 2)
                };
                agnosticNmsCheck.Checked += (s, e) => PublishAgnosticNms();
                agnosticNmsCheck.Unchecked += (s, e) => PublishAgnosticNms();
                perceptionStack.Children.Insert(6, agnosticNmsCheck);

                var nmsNote = Txt("Aynı nesne üzerinde çakışan kutuları sınıfa " +
                                  "bakmadan bastırır. Bir maketin hem dost hem " +
                                  "düşman olarak iki kez algılanmasını önler.",
                                  BrFaint, 10);
                nmsNote.TextWrapping = TextWrapping.Wrap;
                nmsNote.Margin = new Thickness(0, 0, 0, 8);
                perceptionStack.Children.Insert(7, nmsNote);
            }
            BuildEngagementPanel();
            turretEchoNote = BuildTuneGroup(TurretTuningHost, TurretDefs, turretTunes,
                           "/turret/config",
                           "⚠ FIRMWARE DEĞERLERİ BEKLENİYOR. Bu kaydırıcılar, " +
                           "/turret/config_echo firmware'in gerçek geometrisini " +
                           "bildirene kadar kilitlidir.");
            turretEchoNote.Foreground = BrWarn;

            // The defaults in TurretDefs are placeholders, not contract values.
            // Publishing one before the firmware has told us what it actually
            // runs risks pushing a number outside its accepted range -- which
            // is exactly what happened with margin (firmware wants 20..4000,
            // the placeholder was 10, and the bridge rejected the config push).
            //
            // But /turret/config_echo publishes ON CHANGE. If the bridge pushed
            // geometry before this GUI connected -- the normal case -- no echo
            // is coming and a hard lock would disable the tab forever. So the
            // lock is real but escapable, by a deliberate click that says
            // plainly that the values were never confirmed.
            foreach (var r in turretTunes) r.Slider.IsEnabled = false;

            turretUnlockButton = MakeV2Button(
                "Kilidi aç — değerler doğrulanmadı", 260, (s, e) => UnlockTurretTunes(false));
            turretUnlockButton.Background = new SolidColorBrush(Color.FromRgb(0x6A, 0x55, 0x1A));
            if (turretEchoNote.Parent is StackPanel turretStack)
            {
                turretStack.Children.Insert(1, turretUnlockButton);

                // yaw_sign / pitch_sign are the 15th and 16th keys the bridge
                // accepts on /turret/config. These become YSIGN/PSIGN in
                // firmware and are what reverses a manual jog -- unlike the
                // perception signs in the Kalibrasyon tab, which only steer
                // the autonomous aim solver.
                turretStack.Children.Add(SectionHead("Eksen yönleri — FIRMWARE"));
                var tSignNote = Txt("Manuel jog yönünü ters çevirir (YSIGN / PSIGN).",
                                    BrFaint, 10);
                tSignNote.TextWrapping = TextWrapping.Wrap;
                turretStack.Children.Add(tSignNote);

                var tSignRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 6) };
                tSignRow.Children.Add(SignCombo("turret_yaw_sign", "yaw_sign", "/turret/config", "Yaw", 1));
                tSignRow.Children.Add(SignCombo("turret_pitch_sign", "pitch_sign", "/turret/config", "Pitch", 1));
                turretStack.Children.Add(tSignRow);

                turretStack.Children.Add(SectionHead("Servo torku"));
                torqueCheck = new CheckBox
                {
                    Content = "Tork açık (motorlar pozisyonu tutar)",
                    Foreground = Brushes.White,
                    FontFamily = FF,
                    FontSize = 12,
                    IsChecked = true,
                    Margin = new Thickness(0, 2, 0, 4)
                };
                torqueCheck.Checked += (s, e) => PublishTorque();
                torqueCheck.Unchecked += (s, e) => PublishTorque();
                turretStack.Children.Add(torqueCheck);

                var torqueNote = Txt("Tork kapalıyken taret elle döndürülebilir. " +
                                     "Kapatmadan önce namlunun düşmeyeceğinden emin olun.",
                                     BrWarn, 10);
                torqueNote.TextWrapping = TextWrapping.Wrap;
                turretStack.Children.Add(torqueNote);
            }
            BuildCalibrationPanel();
            BuildMissionsPanel();
        }

        /// Subscriptions for the V2 topics. Called from InitializeRosBridge.
        private void SubscribeV2Topics()
        {
            ros.Subscribe("/perception/targets", OnTargets);
            ros.Subscribe("/engagement/status", OnEngagementStatus);
            ros.Subscribe("/perception/status", OnPerceptionStatus);
            ros.Subscribe("/turret/telemetry", OnTelemetry);
            ros.Subscribe("/turret/config_echo", OnConfigEcho);
        }

        // ══════════════════════════════════════════════════════════════════
        //  Safety strip
        // ══════════════════════════════════════════════════════════════════
        private void BuildSafetyStrip()
        {
            var stack = new StackPanel();

            // ARMED must be unmissable. A small label is not enough: this is a
            // full width red banner that only exists while the firmware
            // reports armed, so its presence alone carries the meaning.
            armedBannerText = new TextBlock
            {
                Text = "⚠  S İ S T E M   A R M E D  —  ATEŞ MÜMKÜN",
                Foreground = Brushes.White,
                FontFamily = FF,
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            armedBanner = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xC0, 0x1A, 0x1A)),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 8),
                Visibility = Visibility.Collapsed,
                Child = armedBannerText
            };
            stack.Children.Add(armedBanner);

            var buttons = new WrapPanel();

            armButton = MakeV2Button("ARM", 110, (s, e) => ToggleArm());
            armButton.Height = 34;
            armButton.FontWeight = FontWeights.Bold;
            buttons.Children.Add(armButton);

            confirmButton = MakeV2Button("ATEŞ ONAYI", 130, (s, e) => ConfirmFire());
            confirmButton.Height = 34;
            confirmButton.FontWeight = FontWeights.Bold;
            confirmButton.Background = new SolidColorBrush(Color.FromRgb(0x6A, 0x24, 0x24));
            confirmButton.IsEnabled = false;
            confirmButton.ToolTip = "Yarı otomatik modda tek atış onayı (/fire/confirm)";
            buttons.Children.Add(confirmButton);

            estopResetButton = MakeV2Button("E-STOP SIFIRLA", 150, (s, e) => ResetEstop());
            estopResetButton.Height = 34;
            estopResetButton.ToolTip = "Acil durdurma mandalını kaldırır (/system/estop_reset)";
            buttons.Children.Add(estopResetButton);

            stack.Children.Add(buttons);

            var timers = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            timers.Children.Add(lockText = Txt("Kilit: —", BrDim, 11));
            timers.Children.Add(dwellText = Txt("   Bekleme: —", BrDim, 11));
            timers.Children.Add(cooldownText = Txt("   Soğuma: —", BrDim, 11));
            stack.Children.Add(timers);

            SafetyHost.Children.Add(stack);
        }

        // ══════════════════════════════════════════════════════════════════
        //  Target list
        // ══════════════════════════════════════════════════════════════════
        private void BuildTargetsPanel()
        {
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var head = Txt("Hedefler", Brushes.White, 14, true);
            head.Margin = new Thickness(0, 0, 0, 6);
            Grid.SetRow(head, 0);
            grid.Children.Add(head);

            targetPanel = new StackPanel();
            var scroll = new ScrollViewer
            {
                Content = targetPanel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            Grid.SetRow(scroll, 1);
            grid.Children.Add(scroll);

            targetPanel.Children.Add(Txt("Hedef verisi bekleniyor…", BrDim, 12));

            TargetsHost.Children.Add(grid);
        }

        private UIElement BuildTargetRow(JObject g)
        {
            int gid = JInt(g["group_id"]);
            string allegiance = JStr(g["allegiance"], "");
            bool engageable = JBool(g["engageable"]);
            bool stable = JBool(g["allegiance_stable"]);
            bool hasBalloon = JBool(g["has_balloon"]);
            bool isSelected = gid == v2SelectedGroupId && gid != 0;

            // Yellow means the allegiance vote has not settled. Firing on an
            // unsettled target risks a friendly, so it is called out in the
            // row colour rather than buried in a field.
            Brush accent = !stable ? BrWarn
                         : allegiance == "dost" ? BrFriend
                         : allegiance == "dusman" ? BrEnemy
                         : BrDim;

            var border = new Border
            {
                Background = isSelected ? BrRowSel : BrRowBg,
                BorderBrush = isSelected ? BrOk : BrStroke,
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
            var gidText = Txt($"G{gid}", accent, 14, true);
            gidText.Width = 40;
            title.Children.Add(gidText);
            title.Children.Add(Txt(FamilyLabelTr(JStr(g["family"], "")), accent, 13, true));
            title.Children.Add(Txt(allegiance == "dost" ? "  DOST"
                                 : allegiance == "dusman" ? "  DÜŞMAN"
                                 : "  NÖTR", accent, 12));
            if (!stable)
                title.Children.Add(Txt("  [belirsiz]", BrWarn, 11));
            info.Children.Add(title);

            string range = JStr(g["distance_m"], "—");
            string src = JStr(g["range_source"], "none");
            string srcTr = src == "balloon" ? "balon" : src == "aircraft" ? "uçak" : "yok";

            var aimErr = g["angular_error_deg"];
            string err = (aimErr == null || aimErr.Type == JTokenType.Null)
                ? "—" : $"{JDbl(aimErr, 0):0.00}°";

            var disagree = g["range_disagreement"];
            string dis = (disagree == null || disagree.Type == JTokenType.Null)
                ? "—" : $"{JDbl(disagree, 0):0.00}";

            var line2 = Txt($"Menzil {range} m ({srcTr})   Nişan hatası {err}   " +
                            $"Güven {JDbl(g["confidence"], 0):0.00}   Fark {dis}",
                            BrDim, 11);
            line2.Margin = new Thickness(0, 2, 0, 0);
            info.Children.Add(line2);

            info.Children.Add(Txt(
                hasBalloon
                    ? $"Balon eşleşti (iz {JStr(g["balloon_track_id"], "—")})"
                    : "BALON YOK — nişan noktası belirsiz",
                hasBalloon ? BrOk : BrBad, 11));

            Grid.SetColumn(info, 0);
            grid.Children.Add(info);

            var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var eng = Txt(engageable ? "ANGAJE EDİLEBİLİR" : "angaje edilemez",
                          engageable ? BrOk : BrDim, 10);
            eng.HorizontalAlignment = HorizontalAlignment.Right;
            eng.Margin = new Thickness(0, 0, 0, 4);
            right.Children.Add(eng);

            var pick = MakeV2Button(isSelected ? "SEÇİLİ" : "Seç", 80, (s, e) => SelectGroup(gid));
            pick.Background = isSelected ? new SolidColorBrush(Color.FromRgb(0x2A, 0x5A, 0x2A)) : BrBtn;
            right.Children.Add(pick);

            Grid.SetColumn(right, 1);
            grid.Children.Add(right);

            border.Child = grid;
            return border;
        }

        // ══════════════════════════════════════════════════════════════════
        //  Interlocks
        //
        //  Two columns, because fifteen single-column rows do not fit in the
        //  space available and scrolling a safety checklist means the
        //  operator reads half of it.
        // ══════════════════════════════════════════════════════════════════
        private void BuildInterlockPanel()
        {
            var outer = new Grid();
            outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            outer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var head = Txt("Ateş Şartları", Brushes.White, 14, true);
            head.Margin = new Thickness(0, 0, 0, 4);
            Grid.SetRow(head, 0);
            outer.Children.Add(head);

            blockerSummary = Txt("Durum bekleniyor…", BrDim, 12);
            blockerSummary.TextWrapping = TextWrapping.Wrap;
            blockerSummary.Margin = new Thickness(0, 0, 0, 6);
            Grid.SetRow(blockerSummary, 1);
            outer.Children.Add(blockerSummary);

            interlockGrid = new Grid();
            interlockGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            interlockGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            int perColumn = (InterlockTable.Length + 1) / 2;   // 8 then 7
            for (int r = 0; r < perColumn; r++)
                interlockGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            for (int i = 0; i < InterlockTable.Length; i++)
            {
                var (key, label) = InterlockTable[i];
                int col = i < perColumn ? 0 : 1;
                int row = i < perColumn ? i : i - perColumn;

                var rowPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 1, 8, 1)
                };

                // Starts as a dash. Nothing has been evaluated yet, and a tick
                // before the first status message would be a lie.
                var mark = Txt("—", BrDim, 13, true);
                mark.Width = 18;
                interlockMarks[key] = mark;
                rowPanel.Children.Add(mark);

                var lbl = Txt(label, BrFaint, 11);
                lbl.TextTrimming = TextTrimming.CharacterEllipsis;
                interlockLabels[key] = lbl;
                rowPanel.Children.Add(lbl);

                Grid.SetColumn(rowPanel, col);
                Grid.SetRow(rowPanel, row);
                interlockGrid.Children.Add(rowPanel);
            }

            Grid.SetRow(interlockGrid, 2);
            outer.Children.Add(interlockGrid);

            InterlocksHost.Children.Add(outer);
        }

        private void UpdateInterlocks(JObject payload)
        {
            // The node publishes only the FAILING conditions, which keeps the
            // message small. Anything not listed is satisfied -- but only if
            // the node actually got as far as evaluating it.
            var blockers = new HashSet<string>();
            if (payload["blockers"] is JArray arr)
                foreach (var b in arr) blockers.Add(b.ToString());

            string text = JStr(payload["blocker_text"], "");

            // In manual mode the engagement node returns early after the mode
            // check. The other fourteen conditions are UNKNOWN, not satisfied.
            // Rendering them green would be a checklist that reports passing
            // conditions it never looked at, which is worse than no checklist.
            //
            // The mode used here is the one the BACKEND reports, not the GUI's
            // radio buttons: if a mode change failed to send, the radios can
            // disagree with reality and the backend is the authority.
            bool evaluated = v2BackendMode != "manual";

            if (!evaluated)
            {
                blockerSummary.Text =
                    "MANUEL MOD — yalnızca mod şartı değerlendirildi. " +
                    "Diğer on dört şart BİLİNMİYOR (çizgi), sağlanmış değil.";
                blockerSummary.Foreground = BrDim;
            }
            else if (blockers.Count == 0 && string.IsNullOrEmpty(text))
            {
                blockerSummary.Text = "✔ Tüm şartlar sağlandı — ateşe hazır";
                blockerSummary.Foreground = BrOk;
            }
            else if (blockers.Count == 0)
            {
                // The node reported a reason that is not one of the fifteen
                // named interlocks -- "no engageable target". It returned
                // before evaluating any of them, so ticks here would claim
                // conditions were checked against a target that does not
                // exist.
                blockerSummary.Text = text + " — şartlar değerlendirilmedi";
                blockerSummary.Foreground = BrWarn;
                evaluated = false;
            }
            else
            {
                blockerSummary.Text = string.IsNullOrEmpty(text)
                    ? $"{blockers.Count} şart sağlanmıyor"
                    : text;
                blockerSummary.Foreground = BrWarn;
            }

            foreach (var (key, _) in InterlockTable)
            {
                bool unknown = !evaluated && key != "mode_permits_fire";
                bool blocked = blockers.Contains(key);

                var mark = interlockMarks[key];
                var lbl = interlockLabels[key];

                mark.Text = unknown ? "—" : (blocked ? "✘" : "✔");
                mark.Foreground = unknown ? BrDim : (blocked ? BrBad : BrOk);
                lbl.Foreground = unknown ? BrFaint : (blocked ? BrBad : BrDim);
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Telemetry tab
        // ══════════════════════════════════════════════════════════════════
        private void BuildTelemetryPanel()
        {
            var stack = new StackPanel();

            teleServoText = Txt("Servo: —", BrDim, 12);
            teleServoText.Margin = new Thickness(0, 0, 0, 2);
            stack.Children.Add(teleServoText);

            teleLinkText = Txt("Bağlantı: —", BrDim, 12);
            teleLinkText.Margin = new Thickness(0, 0, 0, 2);
            stack.Children.Add(teleLinkText);

            teleAgeText = Txt("Veri yaşı: —", BrDim, 12);
            teleAgeText.Margin = new Thickness(0, 0, 0, 8);
            stack.Children.Add(teleAgeText);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            int perColumn = (TelemetryDefs.Length + 1) / 2;
            for (int r = 0; r < perColumn; r++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            for (int i = 0; i < TelemetryDefs.Length; i++)
            {
                var (key, label) = TelemetryDefs[i];
                int col = i < perColumn ? 0 : 1;
                int row = i < perColumn ? i : i - perColumn;

                var line = new Grid { Margin = new Thickness(0, 1, 10, 1) };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var l = Txt(label, BrDim, 11);
                Grid.SetColumn(l, 0);
                line.Children.Add(l);

                var v = Txt("—", Brushes.White, 11, true);
                Grid.SetColumn(v, 1);
                line.Children.Add(v);
                teleValues[key] = v;

                Grid.SetColumn(line, col);
                Grid.SetRow(line, row);
                grid.Children.Add(line);
            }

            stack.Children.Add(grid);
            TelemetryHost.Children.Add(stack);
        }

        // ══════════════════════════════════════════════════════════════════
        //  Tuning groups
        // ══════════════════════════════════════════════════════════════════
        private TextBlock BuildTuneGroup(
            Grid host,
            (string K, string L, double Min, double Max, double Def, string F, bool I, string T)[] defs,
            List<TuneRow> into,
            string topic,
            string note)
        {
            var stack = new StackPanel();

            var noteText = Txt(note, BrFaint, 10);
            noteText.TextWrapping = TextWrapping.Wrap;
            noteText.Margin = new Thickness(0, 0, 0, 8);
            stack.Children.Add(noteText);

            foreach (var d in defs)
                into.Add(AddTuneRow(stack, d, topic));

            host.Children.Add(stack);
            return noteText;
        }

        private TuneRow AddTuneRow(
            Panel parent,
            (string K, string L, double Min, double Max, double Def, string F, bool I, string T) d,
            string topic)
        {
            var row = new TuneRow
            {
                Key = d.K,
                Display = d.L,
                Fmt = d.F,
                IsInt = d.I,
                Topic = topic
            };

            var head = new Grid { Margin = new Thickness(0, 0, 0, 1) };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = Txt(d.L, BrDim, 11);
            label.ToolTip = d.T;
            Grid.SetColumn(label, 0);
            head.Children.Add(label);

            row.ValueLabel = Txt(d.Def.ToString(d.F, CultureInfo.InvariantCulture), Brushes.White, 11, true);
            Grid.SetColumn(row.ValueLabel, 1);
            head.Children.Add(row.ValueLabel);

            parent.Children.Add(head);

            row.Slider = new Slider
            {
                Minimum = d.Min,
                Maximum = d.Max,
                Value = d.Def,
                IsSnapToTickEnabled = d.I,
                TickFrequency = d.I ? 1 : 0,
                Margin = new Thickness(0, 0, 0, 8),
                ToolTip = d.T
            };

            row.Slider.ValueChanged += (s, e) =>
            {
                row.ValueLabel.Text = row.Slider.Value.ToString(row.Fmt, CultureInfo.InvariantCulture);
            };

            // Publish on release only. Publishing on ValueChanged would send
            // one message per pixel of drag and flood the node.
            row.Slider.PreviewMouseUp += (s, e) => PublishTune(row);
            row.Slider.KeyUp += (s, e) => PublishTune(row);

            parent.Children.Add(row.Slider);
            return row;
        }

        // The axis limits are the one pair protocol.py validates against each
        // other: build_yaw_limits raises if min >= max. The bridge rebuilds
        // BOTH from its stored config on every push, so sending one bad half
        // is enough to raise -- and a raised builder is caught by connect() as
        // a link failure. Refuse locally instead of taking the turret offline.
        private static readonly Dictionary<string, (string Other, bool ThisIsMin, string Axis)> LimitPairs =
            new()
            {
                { "yaw_min_deg",   ("yaw_max_deg",   true,  "Yaw") },
                { "yaw_max_deg",   ("yaw_min_deg",   false, "Yaw") },
                { "pitch_min_deg", ("pitch_max_deg", true,  "Pitch") },
                { "pitch_max_deg", ("pitch_min_deg", false, "Pitch") },
            };

        private void PublishTune(TuneRow row)
        {
            if (LimitPairs.TryGetValue(row.Key, out var pair))
            {
                var other = turretTunes.FirstOrDefault(r => r.Key == pair.Other);
                if (other != null)
                {
                    double lo = pair.ThisIsMin ? row.Slider.Value : other.Slider.Value;
                    double hi = pair.ThisIsMin ? other.Slider.Value : row.Slider.Value;

                    if (lo >= hi)
                    {
                        LogMessage("ERROR",
                            $"{pair.Axis} sınırı gönderilmedi: alt sınır ({lo:0.0}°) " +
                            $"üst sınırdan ({hi:0.0}°) küçük olmalı");
                        return;
                    }
                }
            }

            // Numbers enter the JObject as numbers. Interpolating them into a
            // string would emit "0,42" on a Turkish Windows and the node would
            // reject the whole message -- silently, from the GUI's point of view.
            JToken value = row.IsInt
                ? (JToken)(int)Math.Round(row.Slider.Value)
                : (JToken)Math.Round(row.Slider.Value, 4);

            PublishConfigKey(row.Topic, row.Key, value, row.Display);
        }

        /// Applies a value that came back from the backend, without publishing.
        /// Skipped while the operator has the slider grabbed, so an echo cannot
        /// yank the handle out from under them mid-drag.
        private void ApplyEcho(List<TuneRow> group, string key, JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return;
            var row = group.FirstOrDefault(r => r.Key == key);
            if (row == null) return;
            if (row.Slider.IsMouseCaptureWithin || row.Slider.IsKeyboardFocusWithin) return;

            double v = JDbl(token, row.Slider.Value);
            if (v < row.Slider.Minimum) row.Slider.Minimum = v;
            if (v > row.Slider.Maximum) row.Slider.Maximum = v;
            if (Math.Abs(v - row.Slider.Value) < 1e-9) return;

            row.Slider.Value = v;
            row.ValueLabel.Text = v.ToString(row.Fmt, CultureInfo.InvariantCulture);
        }

        // ══════════════════════════════════════════════════════════════════
        //  Engagement tab: sliders plus the non-slider controls
        // ══════════════════════════════════════════════════════════════════
        private void BuildEngagementPanel()
        {
            var stack = new StackPanel();

            var note = Txt("Angajman ayarları. Kaydırıcı bırakıldığında yayınlanır. " +
                           "Buradaki nişan toleransı ATEŞ KAPISIDIR; firmware ATOL " +
                           "değeri Taret sekmesindedir.", BrFaint, 10);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 0, 0, 8);
            stack.Children.Add(note);

            // Priority mode
            stack.Children.Add(Txt("Öncelik modu", BrDim, 11));
            priorityModeCombo = new ComboBox
            {
                Margin = new Thickness(0, 2, 0, 8),
                FontFamily = FF,
                FontSize = 12
            };
            priorityModeCombo.Items.Add("distance");
            priorityModeCombo.Items.Add("class");
            priorityModeCombo.Items.Add("cost");
            priorityModeCombo.SelectedIndex = 0;
            priorityModeCombo.SelectionChanged += (s, e) =>
            {
                if (suppressPriorityMode) return;
                var v = priorityModeCombo.SelectedItem as string;
                if (string.IsNullOrEmpty(v)) return;
                PublishConfigKey("/engagement/config", "priority_mode", v, "Öncelik modu");
            };
            stack.Children.Add(priorityModeCombo);

            // require_range
            requireRangeCheck = new CheckBox
            {
                Content = "Menzil zorunlu (require_range)",
                Foreground = Brushes.White,
                FontFamily = FF,
                FontSize = 12,
                IsChecked = true,
                Margin = new Thickness(0, 0, 0, 10)
            };
            requireRangeCheck.Checked += (s, e) => PublishRequireRange();
            requireRangeCheck.Unchecked += (s, e) => PublishRequireRange();
            stack.Children.Add(requireRangeCheck);

            // Sliders
            foreach (var d in EngagementDefs)
                engagementTunes.Add(AddTuneRow(stack, d, "/engagement/config"));

            // threat_rank
            stack.Children.Add(Txt("Tehdit sıralaması (1 = en yüksek öncelik)", BrDim, 11));
            var trGrid = new Grid { Margin = new Thickness(0, 4, 0, 6) };
            trGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            trGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            trGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            trGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var families = new[]
            {
                ("roket", "Balistik Füze", "1"),
                ("f16", "Savaş Uçağı", "2"),
                ("helikopter", "Helikopter", "3"),
                ("drone", "Mini/Mikro İHA", "4")
            };
            for (int i = 0; i < families.Length; i++)
            {
                var (key, display, def) = families[i];
                var cell = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
                var cl = Txt(display, BrFaint, 9);
                cl.TextWrapping = TextWrapping.Wrap;
                cell.Children.Add(cl);
                var box = new TextBox
                {
                    Text = def,
                    FontFamily = FF,
                    FontSize = 12,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                threatRankBoxes[key] = box;
                cell.Children.Add(box);
                Grid.SetColumn(cell, i);
                trGrid.Children.Add(cell);
            }
            stack.Children.Add(trGrid);

            var trBtn = MakeV2Button("Tehdit sıralamasını gönder", 220, (s, e) => PublishThreatRank());
            stack.Children.Add(trBtn);

            EngagementTuningHost.Children.Add(stack);
        }

        private void PublishRequireRange()
        {
            if (suppressRequireRange) return;
            PublishConfigKey("/engagement/config", "require_range",
                             requireRangeCheck.IsChecked == true, "Menzil zorunlu");
        }

        private void PublishThreatRank()
        {
            var obj = new JObject();
            foreach (var kv in threatRankBoxes)
            {
                if (!int.TryParse(kv.Value.Text.Trim(),
                                  NumberStyles.Integer, CultureInfo.InvariantCulture, out int rank))
                {
                    LogMessage("ERROR", $"Tehdit sıralaması geçersiz: {kv.Key} = '{kv.Value.Text}'");
                    return;
                }
                obj[kv.Key] = rank;
            }
            PublishConfigKey("/engagement/config", "threat_rank", obj, "Tehdit sıralaması");
        }

        // ══════════════════════════════════════════════════════════════════
        //  Calibration tab
        // ══════════════════════════════════════════════════════════════════
        private void BuildCalibrationPanel()
        {
            var stack = new StackPanel();

            var note = Txt("Saha kalibrasyonu. Bu değerler tarete ve mercege özgüdür; " +
                           "görev dosyalarına dahil EDİLMEZ, çünkü aşamalar arasında değişmezler.",
                           BrFaint, 10);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 0, 0, 10);
            stack.Children.Add(note);

            // ── Boresight ──
            stack.Children.Add(SectionHead("Boresight (normalize, 0..1)"));
            AddCalibBox(stack, "boresight_x_norm", "Boresight X", "0.5");
            AddCalibBox(stack, "boresight_y_norm", "Boresight Y", "0.5");
            AddCalibBox(stack, "fx_norm", "fx_norm (odak / genişlik)", "0.6182");
            stack.Children.Add(MakeV2Button("Boresight gönder", 180, (s, e) =>
            {
                if (!TryCalib("boresight_x_norm", out double bx)) return;
                if (!TryCalib("boresight_y_norm", out double by)) return;
                if (!TryCalib("fx_norm", out double fx)) return;
                PublishConfigKey("/perception/config", "boresight_x_norm", bx, "Boresight X");
                PublishConfigKey("/perception/config", "boresight_y_norm", by, "Boresight Y");
                PublishConfigKey("/perception/config", "fx_norm", fx, "fx_norm");
            }));

            // ── Gear ratio measurement ──
            stack.Children.Add(SectionHead("Dişli oranı ölçümü"));
            var gearNote = Txt("1) Başlangıcı kaydedin. 2) MANUEL modda tek yönde " +
                               "mümkün olduğunca çevirin (30° üzeri daha doğru " +
                               "sonuç verir). 3) Hesaplayın. Ölçüm tarete " +
                               "hareket komutu VERMEZ.", BrFaint, 10);
            gearNote.TextWrapping = TextWrapping.Wrap;
            gearNote.Margin = new Thickness(0, 0, 0, 6);
            stack.Children.Add(gearNote);

            var gearRow = new WrapPanel();
            gearRow.Children.Add(MakeV2Button("1. Başlangıcı kaydet", 170, (s, e) => CalCaptureStart()));
            gearRow.Children.Add(MakeV2Button("2. Hesapla", 120, (s, e) => CalCompute()));
            gearRow.Children.Add(MakeV2Button("3. Uygula", 120, (s, e) => CalApply()));
            stack.Children.Add(gearRow);

            calStatus = Txt("Ölçüm yapılmadı.", BrDim, 11);
            calStatus.TextWrapping = TextWrapping.Wrap;
            calStatus.Margin = new Thickness(0, 2, 0, 6);
            stack.Children.Add(calStatus);

            // ── Axis zeroing ──
            stack.Children.Add(SectionHead("Eksen sıfırlama"));
            var zeroNote = Txt("Tareti istenen sıfır konumuna getirin, sonra " +
                               "sıfırlayın. DİKKAT: sıfır noktası değişince eksen " +
                               "SINIRLARI da kayar — sıfırlamadan sonra sınırları " +
                               "yeniden kontrol edin.", BrWarn, 10);
            zeroNote.TextWrapping = TextWrapping.Wrap;
            zeroNote.Margin = new Thickness(0, 0, 0, 6);
            stack.Children.Add(zeroNote);

            var zeroRow = new WrapPanel();
            zeroRow.Children.Add(MakeV2Button("Yaw sıfırla", 130, (s, e) =>
                SendTurretCommand("zero_yaw",
                    "Mevcut yaw konumu 0° olarak ayarlanacak.\n\n" +
                    "Yaw eksen sınırları bu yeni sıfıra göre kayacaktır.")));
            zeroRow.Children.Add(MakeV2Button("Pitch sıfırla", 130, (s, e) =>
                SendTurretCommand("zero_pitch",
                    "Mevcut pitch konumu home olarak ayarlanacak.\n\n" +
                    "Pitch eksen sınırları bu yeni home'a göre kayacaktır.")));
            zeroRow.Children.Add(MakeV2Button("Pitch merkeze", 130, (s, e) =>
                SendTurretCommand("center", null)));
            stack.Children.Add(zeroRow);

            // ── Axis signs ──
            stack.Children.Add(SectionHead("Eksen yönleri — NİŞAN ÇÖZÜCÜ"));
            var signNote = Txt("Bu yönler yalnızca otonom nişan hesabını etkiler. " +
                               "Manuel joga etkisi YOKTUR. Manuel yönü ters çevirmek " +
                               "için Taret sekmesindeki firmware yönlerini kullanın.",
                               BrFaint, 10);
            signNote.TextWrapping = TextWrapping.Wrap;
            signNote.Margin = new Thickness(0, 0, 0, 4);
            stack.Children.Add(signNote);
            var signRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            signRow.Children.Add(SignCombo("aim_yaw_sign", "yaw_sign", "/perception/config", "Yaw", 1));
            signRow.Children.Add(SignCombo("aim_pitch_sign", "pitch_sign", "/perception/config", "Pitch", -1));
            stack.Children.Add(signRow);

            // ── Balloon range calibration ──
            stack.Children.Add(SectionHead("Balon menzil kalibrasyonu (piksel)"));
            var calNote = Txt("5, 10 ve 15 m mesafede ölçülen balon piksel çapını girin. " +
                              "Boş bırakılan satır gönderilmez.", BrFaint, 10);
            calNote.TextWrapping = TextWrapping.Wrap;
            calNote.Margin = new Thickness(0, 0, 0, 4);
            stack.Children.Add(calNote);
            AddCalibBox(stack, "cal_5", "5 m — piksel", "");
            AddCalibBox(stack, "cal_10", "10 m — piksel", "");
            AddCalibBox(stack, "cal_15", "15 m — piksel", "");
            stack.Children.Add(MakeV2Button("Balon kalibrasyonu gönder", 220, (s, e) => PublishBalloonCalibration()));

            // ── Drop table ──
            stack.Children.Add(SectionHead("Balistik düşüş tablosu (derece)"));
            var dropNote = Txt("5, 10 ve 15 m mesafede ölçülen düşüş açısı. Ölçülmeden " +
                               "doldurulmamalı: tahmin edilen bir değer, telafi etmemekten kötüdür.",
                               BrFaint, 10);
            dropNote.TextWrapping = TextWrapping.Wrap;
            dropNote.Margin = new Thickness(0, 0, 0, 4);
            stack.Children.Add(dropNote);
            AddCalibBox(stack, "drop_5", "5 m — derece", "");
            AddCalibBox(stack, "drop_10", "10 m — derece", "");
            AddCalibBox(stack, "drop_15", "15 m — derece", "");
            stack.Children.Add(MakeV2Button("Düşüş tablosunu gönder", 220, (s, e) => PublishDropTable()));

            CalibrationHost.Children.Add(stack);
        }

        private void AddCalibBox(Panel parent, string key, string label, string def)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });

            var l = Txt(label, BrDim, 11);
            l.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(l, 0);
            g.Children.Add(l);

            var box = new TextBox { Text = def, FontFamily = FF, FontSize = 12 };
            Grid.SetColumn(box, 1);
            g.Children.Add(box);
            calibBoxes[key] = box;

            parent.Children.Add(g);
        }

        /// yaw_sign and pitch_sign exist on BOTH /perception/config and
        /// /turret/config and mean different things. The perception pair sets
        /// the aim solver's direction and has no effect in manual mode; the
        /// turret pair becomes YSIGN/PSIGN in firmware and is what actually
        /// reverses a jog. dictKey keeps the two apart, since the config key
        /// name is identical.
        private UIElement SignCombo(string dictKey, string configKey, string topic,
                                    string label, int def)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0) };
            sp.Children.Add(Txt(label + " ", BrDim, 11));
            var cb = new ComboBox { Width = 60, FontFamily = FF, FontSize = 12 };
            cb.Items.Add("+1");
            cb.Items.Add("-1");
            cb.SelectedIndex = def > 0 ? 0 : 1;
            cb.SelectionChanged += (s, e) =>
            {
                if (suppressSignCombo) return;
                int v = cb.SelectedIndex == 0 ? 1 : -1;
                PublishConfigKey(topic, configKey, v, label + " yönü");
            };
            sp.Children.Add(cb);
            calibSignCombos[dictKey] = cb;
            return sp;
        }

        private readonly Dictionary<string, ComboBox> calibSignCombos = new();
        private bool suppressSignCombo = false;

        private bool TryCalib(string key, out double value)
        {
            value = 0;
            if (!calibBoxes.TryGetValue(key, out var box)) return false;
            if (TryParseAngle(box.Text.Trim(), out value)) return true;
            LogMessage("ERROR", $"Geçersiz sayı: {key} = '{box.Text}'");
            return false;
        }

        private void PublishBalloonCalibration()
        {
            var pairs = new JArray();
            foreach (var (boxKey, metres) in new[] { ("cal_5", 5.0), ("cal_10", 10.0), ("cal_15", 15.0) })
            {
                string raw = calibBoxes[boxKey].Text.Trim();
                if (string.IsNullOrEmpty(raw)) continue;
                if (!TryParseAngle(raw, out double px))
                {
                    LogMessage("ERROR", $"Geçersiz piksel değeri: {boxKey} = '{raw}'");
                    return;
                }
                pairs.Add(new JArray(metres, px));
            }

            if (pairs.Count == 0)
            {
                LogMessage("WARNING", "Balon kalibrasyonu boş — gönderilmedi");
                return;
            }

            PublishConfigKey("/perception/config", "balloon_calibration", pairs,
                             $"Balon kalibrasyonu ({pairs.Count} nokta)");
        }

        private void PublishDropTable()
        {
            var pairs = new JArray();
            foreach (var (boxKey, metres) in new[] { ("drop_5", 5.0), ("drop_10", 10.0), ("drop_15", 15.0) })
            {
                string raw = calibBoxes[boxKey].Text.Trim();
                if (string.IsNullOrEmpty(raw)) continue;
                if (!TryParseAngle(raw, out double deg))
                {
                    LogMessage("ERROR", $"Geçersiz düşüş değeri: {boxKey} = '{raw}'");
                    return;
                }
                pairs.Add(new JArray(metres, deg));
            }

            // An empty drop_table is a legitimate value: it means no ballistic
            // compensation, which is correct until the drop is measured.
            PublishConfigKey("/perception/config", "drop_table", pairs,
                             pairs.Count == 0 ? "Düşüş tablosu temizlendi"
                                              : $"Düşüş tablosu ({pairs.Count} nokta)");
        }

        // ══════════════════════════════════════════════════════════════════
        //  Missions
        //
        //  Client side only. The backend has no config persistence (open item
        //  V6), so these are plain JSON files on this machine. Loading one
        //  publishes all three config topics at once, which is the difference
        //  between a thirty second stage change and a five minute one.
        //
        //  Calibration values are deliberately NOT included: boresight, drop
        //  table and balloon calibration belong to the rig and the lens, not
        //  to a competition stage. Bundling them would let a stage reload
        //  quietly overwrite a field calibration.
        // ══════════════════════════════════════════════════════════════════
        private static string MissionFolder =>
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "StrikeX", "Gorevler");

        private void BuildMissionsPanel()
        {
            var stack = new StackPanel();

            var note = Txt("Görev dosyaları bu bilgisayarda saklanır. Yükleme, üç " +
                           "yapılandırma konusunu birden yayınlar. Kalibrasyon değerleri " +
                           "dahil değildir.", BrFaint, 10);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 0, 0, 8);
            stack.Children.Add(note);

            stack.Children.Add(Txt("Kayıtlı görevler", BrDim, 11));
            missionCombo = new ComboBox
            {
                Margin = new Thickness(0, 2, 0, 8),
                FontFamily = FF,
                FontSize = 12,
                IsEditable = true
            };
            stack.Children.Add(missionCombo);

            var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            buttons.Children.Add(MakeV2Button("Kaydet", 90, (s, e) => SaveMission()));
            buttons.Children.Add(MakeV2Button("Yükle", 90, (s, e) => LoadMission()));
            buttons.Children.Add(MakeV2Button("Sil", 90, (s, e) => DeleteMission()));
            buttons.Children.Add(MakeV2Button("Klasörü aç", 110, (s, e) => OpenMissionFolder()));
            stack.Children.Add(buttons);

            missionStatus = Txt("—", BrDim, 11);
            missionStatus.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(missionStatus);

            MissionsHost.Children.Add(stack);

            // Starter files are created after /turret/config_echo arrives, not
            // here: written now they would capture placeholder geometry and a
            // later load would push it straight back into the firmware.
            RefreshMissionList();
            missionStatus.Text = "Başlangıç görevleri, firmware geometrisi alındığında oluşturulur.";
        }

        /// Creates Asama-1/2/3 on first run so the operator has something to
        /// edit in place rather than a blank list under time pressure.
        private void EnsureStarterMissions()
        {
            try
            {
                Directory.CreateDirectory(MissionFolder);
                foreach (var name in new[] { "Asama-1", "Asama-2", "Asama-3" })
                {
                    string path = Path.Combine(MissionFolder, name + ".json");
                    if (!File.Exists(path))
                        File.WriteAllText(path, BuildMissionJson(name).ToString(Formatting.Indented));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("❌ Mission folder init failed: " + ex.Message);
            }
        }

        private void RefreshMissionList()
        {
            try
            {
                string current = missionCombo.Text;
                missionCombo.Items.Clear();
                if (Directory.Exists(MissionFolder))
                {
                    foreach (var f in Directory.GetFiles(MissionFolder, "*.json").OrderBy(f => f))
                        missionCombo.Items.Add(Path.GetFileNameWithoutExtension(f));
                }
                if (!string.IsNullOrEmpty(current))
                    missionCombo.Text = current;
                else if (missionCombo.Items.Count > 0)
                    missionCombo.SelectedIndex = 0;
            }
            catch (Exception ex)
            {
                missionStatus.Text = "Liste okunamadı: " + ex.Message;
                missionStatus.Foreground = BrBad;
            }
        }

        private JObject BuildMissionJson(string name)
        {
            var perception = new JObject();
            foreach (var r in perceptionTunes)
                perception[r.Key] = r.IsInt ? (JToken)(int)Math.Round(r.Slider.Value)
                                            : (JToken)Math.Round(r.Slider.Value, 4);

            var engagement = new JObject();
            foreach (var r in engagementTunes)
                engagement[r.Key] = r.IsInt ? (JToken)(int)Math.Round(r.Slider.Value)
                                            : (JToken)Math.Round(r.Slider.Value, 4);
            engagement["priority_mode"] = priorityModeCombo?.SelectedItem as string ?? "distance";
            engagement["require_range"] = requireRangeCheck?.IsChecked == true;

            var tr = new JObject();
            foreach (var kv in threatRankBoxes)
            {
                if (int.TryParse(kv.Value.Text.Trim(), NumberStyles.Integer,
                                 CultureInfo.InvariantCulture, out int rank))
                    tr[kv.Key] = rank;
            }
            if (tr.Count == 4) engagement["threat_rank"] = tr;

            var turret = new JObject();
            foreach (var r in turretTunes)
                turret[r.Key] = r.IsInt ? (JToken)(int)Math.Round(r.Slider.Value)
                                        : (JToken)Math.Round(r.Slider.Value, 4);

            return new JObject
            {
                ["name"] = name,
                ["saved_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["perception"] = perception,
                ["engagement"] = engagement,
                ["turret"] = turret
            };
        }

        private string CurrentMissionName()
        {
            string name = (missionCombo.Text ?? "").Trim();
            if (string.IsNullOrEmpty(name))
                name = missionCombo.SelectedItem as string;
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        private void SaveMission()
        {
            string name = CurrentMissionName();
            if (name == null)
            {
                missionStatus.Text = "Bir görev adı yazın veya seçin.";
                missionStatus.Foreground = BrWarn;
                return;
            }

            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');

            try
            {
                Directory.CreateDirectory(MissionFolder);
                string path = Path.Combine(MissionFolder, name + ".json");
                File.WriteAllText(path, BuildMissionJson(name).ToString(Formatting.Indented));
                RefreshMissionList();
                missionCombo.Text = name;
                missionStatus.Text = $"Kaydedildi: {name}.json";
                missionStatus.Foreground = BrOk;
                LogMessage("COMMAND", $"Görev kaydedildi: {name}");
            }
            catch (Exception ex)
            {
                missionStatus.Text = "Kaydedilemedi: " + ex.Message;
                missionStatus.Foreground = BrBad;
            }
        }

        private void LoadMission()
        {
            string name = CurrentMissionName();
            if (name == null)
            {
                missionStatus.Text = "Yüklenecek görevi seçin.";
                missionStatus.Foreground = BrWarn;
                return;
            }

            string path = Path.Combine(MissionFolder, name + ".json");
            if (!File.Exists(path))
            {
                missionStatus.Text = "Dosya bulunamadı: " + path;
                missionStatus.Foreground = BrBad;
                return;
            }

            JObject doc;
            try
            {
                doc = JObject.Parse(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                missionStatus.Text = "Dosya okunamadı: " + ex.Message;
                missionStatus.Foreground = BrBad;
                return;
            }

            if (!EnsureRos($"Görev '{name}' yüklenemedi")) return;

            // Update the sliders first so the screen matches what is sent, then
            // publish each config topic once as a complete set.
            var perception = doc["perception"] as JObject;
            var engagement = doc["engagement"] as JObject;
            var turret = doc["turret"] as JObject;

            if (perception != null)
            {
                foreach (var p in perception.Properties())
                    ApplyEcho(perceptionTunes, p.Name, p.Value);
                PublishConfigRaw("/perception/config", perception, $"Görev '{name}' — algılama");
            }

            if (engagement != null)
            {
                foreach (var p in engagement.Properties())
                    ApplyEcho(engagementTunes, p.Name, p.Value);

                if (engagement["priority_mode"] != null)
                {
                    suppressPriorityMode = true;
                    priorityModeCombo.SelectedItem = engagement["priority_mode"].ToString();
                    suppressPriorityMode = false;
                }
                if (engagement["require_range"] != null)
                {
                    suppressRequireRange = true;
                    requireRangeCheck.IsChecked = JBool(engagement["require_range"], true);
                    suppressRequireRange = false;
                }
                if (engagement["threat_rank"] is JObject trj)
                {
                    foreach (var kv in threatRankBoxes)
                        if (trj[kv.Key] != null)
                            kv.Value.Text = JInt(trj[kv.Key]).ToString(CultureInfo.InvariantCulture);
                }

                PublishConfigRaw("/engagement/config", engagement, $"Görev '{name}' — angajman");
            }

            if (turret != null)
            {
                foreach (var p in turret.Properties())
                    ApplyEcho(turretTunes, p.Name, p.Value);
                PublishConfigRaw("/turret/config", turret, $"Görev '{name}' — taret");
            }

            missionStatus.Text = $"Yüklendi ve yayınlandı: {name}";
            missionStatus.Foreground = BrOk;
            LogMessage("COMMAND", $"Görev yüklendi: {name} (üç yapılandırma konusu yayınlandı)");
        }

        private void DeleteMission()
        {
            string name = CurrentMissionName();
            if (name == null) return;

            var answer = System.Windows.MessageBox.Show(
                $"'{name}' görev dosyası silinsin mi?",
                "Görev Sil", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;

            try
            {
                string path = Path.Combine(MissionFolder, name + ".json");
                if (File.Exists(path)) File.Delete(path);
                RefreshMissionList();
                missionStatus.Text = $"Silindi: {name}";
                missionStatus.Foreground = BrDim;
            }
            catch (Exception ex)
            {
                missionStatus.Text = "Silinemedi: " + ex.Message;
                missionStatus.Foreground = BrBad;
            }
        }

        private void OpenMissionFolder()
        {
            try
            {
                Directory.CreateDirectory(MissionFolder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = MissionFolder,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                missionStatus.Text = "Klasör açılamadı: " + ex.Message;
                missionStatus.Foreground = BrBad;
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  ROS callbacks. All arrive on a background thread.
        // ══════════════════════════════════════════════════════════════════
        // /perception/targets arrives at ~29 Hz. Rebuilding every row at that
        // rate creates thousands of WPF elements a second on the same thread
        // that is decoding video, and a blocking Invoke would stall the
        // websocket read loop behind it.
        //
        // Two defences: coalesce (skip a message if the previous update has
        // not been drawn yet) and throttle the list rebuild to ~7 Hz. The
        // range readout and the error plot still update on every message,
        // because they are a text assignment and an array append.
        private volatile bool targetsUiPending = false;
        private DateTime lastTargetListBuild = DateTime.MinValue;
        private static readonly TimeSpan TargetListInterval = TimeSpan.FromMilliseconds(140);

        private void OnTargets(JObject msg)
        {
            var payload = Inner(msg);
            if (payload == null) return;

            if (targetsUiPending) return;
            targetsUiPending = true;

            dispatcher.BeginInvoke(new Action(() =>
            {
                try { UpdateTargetsUi(payload); }
                catch (Exception ex) { Console.WriteLine("❌ Targets UI error: " + ex.Message); }
                finally { targetsUiPending = false; }
            }));
        }

        private void UpdateTargetsUi(JObject payload)
        {
            {
                HdrLatencyText.Text = $"   Gecikme: {JDbl(payload["latency_ms"], 0):0.0} ms";

                var groups = payload["groups"] as JArray;

                bool rebuild = (DateTime.UtcNow - lastTargetListBuild) >= TargetListInterval;

                if (groups == null || groups.Count == 0)
                {
                    if (rebuild)
                    {
                        lastTargetListBuild = DateTime.UtcNow;
                        targetPanel.Children.Clear();
                        targetPanel.Children.Add(Txt("Hedef yok", BrDim, 12));
                    }
                    RangeTextBlock.Text = "Menzil: --- m";
                    return;
                }

                if (rebuild)
                {
                    lastTargetListBuild = DateTime.UtcNow;
                    targetPanel.Children.Clear();
                    foreach (var g in groups.OfType<JObject>())
                        targetPanel.Children.Add(BuildTargetRow(g));
                }

                // The range readout and the error plot both follow the target
                // the operator selected, falling back to the one the backend
                // selected if the operator has not chosen.
                int follow = v2SelectedGroupId != 0
                    ? v2SelectedGroupId
                    : JInt(payload["selected_group_id"]);

                // No fallback to groups[0]. With nothing selected, falling back
                // to the first group made the error plot show a target the
                // operator was not looking at -- and a plot that silently
                // changes which target it refers to is worse than a blank one.
                JObject shown = follow == 0
                    ? null
                    : groups.OfType<JObject>()
                            .FirstOrDefault(g => JInt(g["group_id"]) == follow);

                if (shown == null)
                {
                    RangeTextBlock.Text = "Menzil: --- m";
                    return;
                }

                if (shown != null)
                {
                    var d = shown["distance_m"];
                    RangeTextBlock.Text = (d == null || d.Type == JTokenType.Null)
                        ? "Menzil: --- m"
                        : $"Menzil: {JDbl(d, 0):0.0} m";

                    // The error plot used to be fed by /vision/error, which no
                    // longer exists. aim.pixel_error_x / _y carry the same
                    // signal and are in the contract.
                    if (shown["aim"] is JObject aim
                        && aim["pixel_error_x"] != null
                        && aim["pixel_error_x"].Type != JTokenType.Null)
                    {
                        errorPlotWindow?.AddError(
                            JDbl(aim["pixel_error_x"], 0),
                            JDbl(aim["pixel_error_y"], 0));
                    }
                }
            }
        }

        private void OnEngagementStatus(JObject msg)
        {
            var payload = Inner(msg);
            if (payload == null) return;

            dispatcher.Invoke(() =>
            {
                v2BackendMode = JStr(payload["mode"], "manual");
                HdrModeText.Text = ModeLabelTr(v2BackendMode);
                HdrModeText.Foreground = v2BackendMode == "full_auto" ? BrBad
                                       : v2BackendMode == "semi_auto" ? BrWarn : BrDim;

                // Keep the radio buttons honest about what the backend is
                // actually doing, without publishing a mode as a side effect.
                // Deferred briefly after an operator command so the dot does
                // not flicker back while the node is still switching.
                if ((DateTime.UtcNow - lastModeCommandUtc).TotalSeconds > 1.5)
                {
                    SetModeSelection(v2BackendMode);
                    lastAcceptedMode = v2BackendMode;
                }

                v2Armed = JBool(payload["armed"]);
                armButton.Content = v2Armed ? "DISARM" : "ARM";
                armButton.Background = v2Armed
                    ? new SolidColorBrush(Color.FromRgb(0x8B, 0x2A, 0x2A))
                    : BrBtn;
                armedBanner.Visibility = v2Armed ? Visibility.Visible : Visibility.Collapsed;

                v2Estop = JBool(payload["estop"]);
                HdrEstopText.Text = v2Estop ? "AKTİF" : "kapalı";
                HdrEstopText.Foreground = v2Estop ? BrBad : BrOk;

                HdrShotsText.Text = JInt(payload["shots_fired"]).ToString(CultureInfo.InvariantCulture);

                dwellText.Text = $"   Bekleme: {JDbl(payload["dwell_s"], 0):0.00} s";
                cooldownText.Text = $"   Soğuma: {JDbl(payload["cooldown_s"], 0):0.00} s";

                var target = payload["target"];
                v2HasTarget = target != null && target.Type != JTokenType.Null;

                bool settled = false;
                if (payload["selector"] is JObject sel)
                {
                    settled = JBool(sel["lock_settled"]);
                    int gid = JInt(sel["current_group_id"]);
                    lockText.Text = $"Kilit: G{gid}  {JDbl(sel["lock_age_s"], 0):0.0} s" +
                                    (settled ? "  (oturdu)" : "");
                    lockText.Foreground = settled ? BrOk : BrDim;
                }

                // Fire confirm only means anything in semi-auto with a locked
                // target. Leaving it enabled in manual invites a click that
                // does nothing and teaches the operator the button is broken.
                confirmButton.IsEnabled =
                    v2BackendMode == "semi_auto" && v2HasTarget && settled;

                teleAgeText.Text =
                    $"Veri yaşı: algı {JDbl(payload["perception_age_s"], 0):0.00} s   " +
                    $"taret {JDbl(payload["turret_age_s"], 0):0.00} s";

                UpdateInterlocks(payload);
                ApplyEngagementEcho(payload);
            });
        }

        /// Initialises the engagement sliders from the values the node reports.
        private void ApplyEngagementEcho(JObject payload)
        {
            if (payload["interlocks"] is JObject il)
            {
                foreach (var key in new[]
                {
                    "min_range_m", "max_range_m", "aim_tolerance_deg", "dwell_s",
                    "cooldown_s", "turret_stale_s", "perception_stale_s"
                })
                    ApplyEcho(engagementTunes, key, il[key]);

                if (il["require_range"] != null && !requireRangeCheck.IsFocused)
                {
                    suppressRequireRange = true;
                    requireRangeCheck.IsChecked = JBool(il["require_range"], true);
                    suppressRequireRange = false;
                }
            }

            if (payload["selector"] is JObject sel)
            {
                ApplyEcho(engagementTunes, "min_lock_s", sel["min_lock_s"]);
                ApplyEcho(engagementTunes, "lock_grace_s", sel["lock_grace_s"]);
                ApplyEcho(engagementTunes, "switch_margin_fraction", sel["switch_margin_fraction"]);
            }

            if (payload["priority"] is JObject pr)
            {
                ApplyEcho(engagementTunes, "w_slew", pr["w_slew"]);
                ApplyEcho(engagementTunes, "w_range", pr["w_range"]);
                ApplyEcho(engagementTunes, "w_threat", pr["w_threat"]);

                string mode = JStr(pr["mode"], null);
                if (mode != null && !priorityModeCombo.IsDropDownOpen
                    && (priorityModeCombo.SelectedItem as string) != mode)
                {
                    suppressPriorityMode = true;
                    if (!priorityModeCombo.Items.Contains(mode))
                        priorityModeCombo.Items.Add(mode);
                    priorityModeCombo.SelectedItem = mode;
                    suppressPriorityMode = false;
                }

                if (pr["threat_rank"] is JObject tr)
                {
                    foreach (var kv in threatRankBoxes)
                    {
                        if (kv.Value.IsFocused) continue;
                        if (tr[kv.Key] != null)
                            kv.Value.Text = JInt(tr[kv.Key]).ToString(CultureInfo.InvariantCulture);
                    }
                }
            }
        }

        private void OnPerceptionStatus(JObject msg)
        {
            var payload = Inner(msg);
            if (payload == null) return;

            dispatcher.Invoke(() =>
            {
                var cam = payload["camera"] as JObject;
                string capture = cam != null ? $"{JDbl(cam["capture_fps"], 0):0.0}" : "—";
                HdrFpsText.Text = $"FPS: yakalama {capture} / işleme " +
                                  $"{JDbl(payload["process_fps"], 0):0.0}" +
                                  $" ({JDbl(payload["cycle_ms"], 0):0.0} ms)";

                var det = payload["detector"] as JObject;
                if (det != null)
                {
                    var timing = det["timing"] as JObject;
                    DetectorInfoText.Text =
                        $"Dedektör: {JStr(det["backend"], "—")} @ {JStr(det["imgsz"], "—")}   " +
                        (timing != null
                            ? $"çıkarım {JDbl(timing["inference"], 0):0.0} ms / toplam {JDbl(timing["total"], 0):0.0} ms   "
                            : "") +
                        $"kare {JStr(det["frames"], "0")}";

                    ApplyEcho(perceptionTunes, "confidence", det["confidence"]);
                    ApplyEcho(perceptionTunes, "nms_iou", det["nms_iou"]);
                }

                if (payload["tracker"] is JObject trk)
                    ApplyEcho(perceptionTunes, "lost_timeout_s", trk["lost_timeout_s"]);

                if (payload["ranger"] is JObject rng)
                    ApplyEcho(perceptionTunes, "balloon_size_m", rng["balloon_size_m"]);

                if (payload["aim"] is JObject aim)
                {
                    ApplyEcho(perceptionTunes, "max_step_deg", aim["max_step_deg"]);
                    SetCalibBox("boresight_x_norm", aim["boresight_x_norm"], "0.0000");
                    SetCalibBox("boresight_y_norm", aim["boresight_y_norm"], "0.0000");
                    SetCalibBox("fx_norm", aim["fx_norm"], "0.0000");
                    SetSignCombo("aim_yaw_sign", aim["yaw_sign"]);
                    SetSignCombo("aim_pitch_sign", aim["pitch_sign"]);
                }
            });
        }

        private void OnTelemetry(JObject msg)
        {
            var payload = Inner(msg);
            if (payload == null) return;

            dispatcher.Invoke(() =>
            {
                calYawTurret = JDbl(payload["yaw_turret"], calYawTurret);
                calPitDeg = JDbl(payload["pit_deg"], calPitDeg);
                calYawEnc = JDbl(payload["yaw_enc"], calYawEnc);
                calPitEnc = JDbl(payload["pit_enc"], calPitEnc);

                string state = JStr(payload["state"], "—");
                HdrStateText.Text = state;
                HdrStateText.Foreground = state == "ESTOP" ? BrBad
                                        : state == "ARMED" ? BrWarn : BrOk;

                foreach (var (key, _) in TelemetryDefs)
                {
                    if (!teleValues.TryGetValue(key, out var tb)) continue;
                    var t = payload[key];
                    if (t == null || t.Type == JTokenType.Null) { tb.Text = "—"; continue; }

                    if (t.Type == JTokenType.Boolean)
                    {
                        bool b = t.ToObject<bool>();
                        tb.Text = b ? "EVET" : "hayır";

                        // For these fields, true is the bad news.
                        bool badWhenTrue = key == "estop" || key == "wd_trip" || key == "firing";
                        // For these, false is the bad news.
                        bool badWhenFalse = key == "yaw_mag" || key == "pit_mag";

                        tb.Foreground = badWhenTrue ? (b ? BrBad : BrDim)
                                      : badWhenFalse ? (b ? BrOk : BrBad)
                                      : (b ? BrOk : BrDim);
                    }
                    else
                    {
                        tb.Text = t.ToString();
                        tb.Foreground = Brushes.White;
                    }
                }

                // Per-axis servo health. A single combined "bus ok" flag once
                // let a working yaw mask a completely dead pitch, so both
                // axes are always named separately.
                bool yawOk = JBool(payload["yaw_bus"], true);
                bool pitOk = JBool(payload["pit_bus"], true);
                teleServoText.Text =
                    $"Servo: yaw {(yawOk ? "✔" : "✘")}   pitch {(pitOk ? "✔" : "✘")}   " +
                    $"{JDbl(payload["volt"], 0):0.0} V   " +
                    $"hata {JStr(payload["yaw_err"], "0")}/{JStr(payload["pit_err"], "0")}";
                teleServoText.Foreground = (yawOk && pitOk) ? BrDim : BrBad;

                bool wd = JBool(payload["wd_trip"]);
                teleLinkText.Text = $"Bağlantı: komut yaşı {JStr(payload["cmd_age"], "—")} ms" +
                                    (wd ? "   WATCHDOG TETİKLENDİ" : "");
                teleLinkText.Foreground = wd ? BrBad : BrDim;
            });
        }

        private void OnConfigEcho(JObject msg)
        {
            var payload = Inner(msg);
            if (payload == null) return;

            dispatcher.Invoke(() =>
            {
                foreach (var kv in ConfigEchoMap)
                    ApplyEcho(turretTunes, kv.Value, payload[kv.Key]);

                SetSignCombo("turret_yaw_sign", payload["ysign"]);
                SetSignCombo("turret_pitch_sign", payload["psign"]);

                if (payload["torque"] != null && torqueCheck != null
                    && !torqueCheck.IsFocused)
                {
                    suppressTorque = true;
                    torqueCheck.IsChecked = JBool(payload["torque"], true);
                    suppressTorque = false;
                }

                if (!turretEchoReceived)
                {
                    UnlockTurretTunes(true);
                }
                else if (turretEchoNote.Foreground == BrWarn)
                {
                    // The operator overrode the lock earlier, but the firmware
                    // has now echoed its real geometry, so the sliders are
                    // trustworthy from here and the warning should retire.
                    turretEchoNote.Text = "Firmware geometrisi alındı ve doğrulandı. " +
                                          "Değişiklikler /turret/config ile gönderilir.";
                    turretEchoNote.Foreground = BrFaint;
                    LogMessage("INFO", "Taret geometrisi firmware tarafından doğrulandı");
                }
            });
        }

        /// Enables the turret sliders. Called either because the firmware
        /// echoed its real geometry (confirmed = true) or because the operator
        /// deliberately overrode the lock (confirmed = false).
        private void UnlockTurretTunes(bool confirmed)
        {
            if (turretEchoReceived) return;
            turretEchoReceived = true;

            foreach (var r in turretTunes) r.Slider.IsEnabled = true;

            if (turretUnlockButton != null)
                turretUnlockButton.Visibility = Visibility.Collapsed;

            if (confirmed)
            {
                turretEchoNote.Text = "Firmware geometrisi alındı ve doğrulandı. " +
                                      "Değişiklikler /turret/config ile gönderilir.";
                turretEchoNote.Foreground = BrFaint;
                LogMessage("INFO", "Taret geometrisi firmware'den alındı");
            }
            else
            {
                turretEchoNote.Text = "⚠ DOĞRULANMADI. Bu kaydırıcılar firmware'in " +
                                      "gerçek değerlerini göstermiyor; gönderilen her " +
                                      "değer mevcut geometrinin üzerine yazar. " +
                                      "Göndermeden önce her birini kontrol edin.";
                turretEchoNote.Foreground = BrWarn;
                LogMessage("WARNING",
                    "Taret ayarları doğrulanmadan açıldı — değerler firmware'i yansıtmıyor");
            }

            // Starter mission files are generated here rather than at startup,
            // so they capture whatever geometry is actually in the sliders.
            EnsureStarterMissions();
            RefreshMissionList();
        }


        private void PublishTorque()
        {
            if (suppressTorque) return;
            bool on = torqueCheck.IsChecked == true;
            PublishConfigKey("/turret/config", "torque", on, "Servo torku");
            LogMessage(on ? "INFO" : "WARNING",
                       on ? "Servo torku AÇILDI" : "Servo torku KAPATILDI — taret elle hareket edebilir");
        }

        private void PublishOrphanBalloons()
        {
            bool on = orphanBalloonCheck.IsChecked == true;
            PublishConfigKey("/perception/config", "track_orphan_balloons", on,
                             "Sahipsiz balon takibi");
            if (on)
                LogMessage("WARNING",
                    "Sahipsiz balon takibi AÇIK — TEST modu, bu hedefler " +
                    "angaje edilemez");
        }

        private void PublishAgnosticNms()
        {
            PublishConfigKey("/perception/config", "agnostic_nms",
                             agnosticNmsCheck.IsChecked == true,
                             "Sınıftan bağımsız NMS");
        }

        /// One-shot turret actions on /turret/command. A bare string, like
        /// /system/mode -- not JSON, and not a config key: config is pushed
        /// again on every connect, and re-zeroing on reconnect would be a
        /// serious fault.
        private void SendTurretCommand(string command, string confirmText)
        {
            if (confirmText != null)
            {
                var answer = System.Windows.MessageBox.Show(
                    confirmText + "\n\nDevam edilsin mi?",
                    "Eksen Sıfırlama",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes) return;
            }

            if (!EnsureRos($"Komut gönderilemedi ({command})")) return;

            ros.Publish("/turret/command", new JObject { ["data"] = command });
            LogMessage("COMMAND", $"Taret komutu: {command}");
        }

        private void CalCaptureStart()
        {
            calStartYawT = calYawTurret;
            calStartPitT = calPitDeg;
            calStartYawE = calYawEnc;
            calStartPitE = calPitEnc;
            calStartCaptured = true;
            calResultValid = false;

            calStatus.Text =
                $"Başlangıç: yaw {calStartYawT:0.00}° (enk {calStartYawE:0.00})   " +
                $"pitch {calStartPitT:0.00}° (enk {calStartPitE:0.00})\n" +
                "Şimdi MANUEL modda tareti tek yönde çevirin, sonra Hesapla.";
            calStatus.Foreground = BrDim;
        }

        private void CalCompute()
        {
            if (!calStartCaptured)
            {
                calStatus.Text = "Önce başlangıcı kaydedin.";
                calStatus.Foreground = BrWarn;
                return;
            }

            double dYawT = calYawTurret - calStartYawT;
            double dPitT = calPitDeg - calStartPitT;
            double dYawE = calYawEnc - calStartYawE;
            double dPitE = calPitEnc - calStartPitE;

            var report = new System.Text.StringBuilder();
            report.AppendLine(
                $"Yaw:   komut {dYawT:0.00}°   enkoder {dYawE:0.00}°");
            report.AppendLine(
                $"Pitch: komut {dPitT:0.00}°   enkoder {dPitE:0.00}°");

            calResultValid = false;

            // An encoder jump beyond 180 degrees means the reading wrapped
            // through zero, and the subtraction is meaningless.
            if (Math.Abs(dYawE) > 180 || Math.Abs(dPitE) > 180)
            {
                report.AppendLine("⚠ Enkoder 0/360 noktasından geçmiş olabilir. " +
                                  "Sarma noktasından uzakta tekrarlayın.");
                calStatus.Text = report.ToString();
                calStatus.Foreground = BrBad;
                return;
            }

            double yawGear = GetTune(turretTunes, "yaw_gear");
            double pitchGear = GetTune(turretTunes, "pitch_gear");

            if (Math.Abs(dYawE) >= 2.0 && Math.Abs(dYawT) >= 2.0)
            {
                calNewYawGear = yawGear * (dYawT / dYawE);
                report.AppendLine(
                    $"→ Yaw dişli: {yawGear:0.000} yerine {calNewYawGear:0.000}");
                calResultValid = true;
            }
            else
            {
                report.AppendLine("Yaw: hareket çok küçük, ölçülmedi (≥2° gerekir).");
                calNewYawGear = yawGear;
            }

            if (Math.Abs(dPitE) >= 2.0 && Math.Abs(dPitT) >= 2.0)
            {
                calNewPitchGear = pitchGear * (dPitT / dPitE);
                report.AppendLine(
                    $"→ Pitch dişli: {pitchGear:0.000} yerine {calNewPitchGear:0.000}");
                calResultValid = true;
            }
            else
            {
                report.AppendLine("Pitch: hareket çok küçük, ölçülmedi (≥2° gerekir).");
                calNewPitchGear = pitchGear;
            }

            // Commanded and measured should track. A large gap is either a
            // wrong gear ratio or mechanical slip, and this measurement alone
            // cannot tell you which.
            double slipYaw = Math.Abs(dYawE) > 0.01
                ? Math.Abs(dYawT / dYawE) : 1.0;
            if (slipYaw > 1.15 || slipYaw < 0.87)
                report.AppendLine("⚠ Yaw'da %15 üzeri sapma: yanlış dişli oranı " +
                                  "VEYA mekanik kayma. Kayışı/kavramayı kontrol edin.");

            calStatus.Text = report.ToString().TrimEnd();
            calStatus.Foreground = calResultValid ? BrOk : BrWarn;
        }

        private void CalApply()
        {
            if (!calResultValid)
            {
                calStatus.Text = "Uygulanacak geçerli bir ölçüm yok.";
                calStatus.Foreground = BrWarn;
                return;
            }

            if (calNewYawGear >= 0.1 && calNewYawGear <= 100.0)
            {
                SetTune(turretTunes, "yaw_gear", calNewYawGear);
                PublishConfigKey("/turret/config", "yaw_gear",
                                 Math.Round(calNewYawGear, 4), "Yaw dişli oranı");
            }
            if (calNewPitchGear >= 0.1 && calNewPitchGear <= 100.0)
            {
                SetTune(turretTunes, "pitch_gear", calNewPitchGear);
                PublishConfigKey("/turret/config", "pitch_gear",
                                 Math.Round(calNewPitchGear, 4), "Pitch dişli oranı");
            }

            calStatus.Text = "Uygulandı. Ölçümü tekrarlayın: komut ve enkoder " +
                             "artık birbirine yakın olmalı.";
            calStatus.Foreground = BrOk;
            calStartCaptured = false;
        }

        private double GetTune(List<TuneRow> group, string key)
        {
            var row = group.FirstOrDefault(r => r.Key == key);
            return row?.Slider.Value ?? 1.0;
        }

        private void SetTune(List<TuneRow> group, string key, double value)
        {
            var row = group.FirstOrDefault(r => r.Key == key);
            if (row == null) return;
            if (value < row.Slider.Minimum || value > row.Slider.Maximum) return;
            row.Slider.Value = value;
            row.ValueLabel.Text = value.ToString(row.Fmt, CultureInfo.InvariantCulture);
        }

        private void SetCalibBox(string key, JToken token, string fmt)
        {
            if (token == null || token.Type == JTokenType.Null) return;
            if (!calibBoxes.TryGetValue(key, out var box)) return;
            if (box.IsFocused) return;
            box.Text = JDbl(token, 0).ToString(fmt, CultureInfo.InvariantCulture);
        }

        private void SetSignCombo(string key, JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return;
            if (!calibSignCombos.TryGetValue(key, out var cb)) return;
            if (cb.IsDropDownOpen) return;
            int want = JInt(token) >= 0 ? 0 : 1;
            if (cb.SelectedIndex == want) return;

            suppressSignCombo = true;
            cb.SelectedIndex = want;
            suppressSignCombo = false;
        }

        // ══════════════════════════════════════════════════════════════════
        //  Actions. Every one of these fails loudly rather than silently.
        // ══════════════════════════════════════════════════════════════════
        private void ToggleArm()
        {
            bool want = !v2Armed;

            if (want)
            {
                var answer = System.Windows.MessageBox.Show(
                    "Sistem ARMED durumuna alınacak. Bu andan sonra ateş " +
                    "komutları firmware tarafından kabul edilir.\n\nDevam edilsin mi?",
                    "ARM", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes) return;
            }

            if (!EnsureRos(want ? "ARM komutu gönderilemedi" : "DISARM komutu gönderilemedi"))
                return;

            ros.Publish("/turret/arm", new JObject { ["data"] = want });
            LogMessage(want ? "WARNING" : "COMMAND",
                       want ? "ARM komutu gönderildi" : "DISARM komutu gönderildi");
        }

        private void ConfirmFire()
        {
            if (!EnsureRos("Ateş onayı gönderilemedi")) return;
            ros.Publish("/fire/confirm", new JObject { ["data"] = true });
            LogMessage("FIRE", "Ateş onayı gönderildi (/fire/confirm)");
        }

        private void ResetEstop()
        {
            var answer = System.Windows.MessageBox.Show(
                "Acil durdurma mandalı kaldırılacak.\n\n" +
                "Fiziksel acil durdurma düğmesinin serbest bırakıldığını ve " +
                "taretin çevresinin güvenli olduğunu doğrulayın.\n\nDevam edilsin mi?",
                "E-Stop Sıfırla", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;

            if (!EnsureRos("E-stop sıfırlama gönderilemedi")) return;

            ros.Publish("/system/estop_reset", new JObject { ["data"] = true });
            LogMessage("WARNING", "E-stop sıfırlama gönderildi");
        }

        private void SelectGroup(int gid)
        {
            int next = (v2SelectedGroupId == gid) ? 0 : gid;

            if (!EnsureRos("Hedef seçimi gönderilemedi")) return;

            // /target/select is Int32, not a JSON string. It is the one
            // published topic in the contract that is not std_msgs/String.
            ros.Publish("/target/select", new JObject { ["data"] = next });
            v2SelectedGroupId = next;
            LogMessage("COMMAND", next == 0
                ? "Hedef seçimi temizlendi"
                : $"Hedef seçildi: G{next}");
        }

        // ══════════════════════════════════════════════════════════════════
        //  Publishing helpers
        // ══════════════════════════════════════════════════════════════════
        private bool EnsureRos(string what)
        {
            if (ros != null && ros.IsConnected) return true;
            LogMessage("ERROR", $"{what}: ROS bağlı değil");
            Console.WriteLine($"❌ {what}: ROS not connected");
            return false;
        }

        /// Publishes a single key. Partial updates keep the GUI from
        /// overwriting backend values the operator never touched.
        private void PublishConfigKey(string topic, string key, JToken value, string display)
        {
            if (!EnsureRos($"{display} gönderilemedi")) return;

            var cfg = new JObject { [key] = value };
            ros.Publish(topic, new JObject { ["data"] = cfg.ToString(Formatting.None) });
            Console.WriteLine($"📤 {topic} ← {cfg.ToString(Formatting.None)}");
        }

        /// Publishes a complete config object. Used by mission load, where
        /// sending the whole set at once is the point.
        private void PublishConfigRaw(string topic, JObject cfg, string display)
        {
            if (!EnsureRos($"{display} gönderilemedi")) return;

            ros.Publish(topic, new JObject { ["data"] = cfg.ToString(Formatting.None) });
            Console.WriteLine($"📤 {topic} ← {cfg.Count} anahtar");
        }

        // ══════════════════════════════════════════════════════════════════
        //  JSON helpers. std_msgs/String carries JSON as a STRING, so every
        //  payload needs a second parse.
        // ══════════════════════════════════════════════════════════════════
        private static JObject Inner(JObject msg)
        {
            try
            {
                string raw = msg?["data"]?.ToString();
                return string.IsNullOrEmpty(raw) ? null : JObject.Parse(raw);
            }
            catch { return null; }
        }

        private static string JStr(JToken t, string fallback) =>
            (t == null || t.Type == JTokenType.Null) ? fallback : t.ToString();

        private static bool JBool(JToken t, bool fallback = false)
        {
            if (t == null || t.Type == JTokenType.Null) return fallback;
            try { return t.ToObject<bool>(); } catch { return fallback; }
        }

        private static int JInt(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return 0;
            try { return t.ToObject<int>(); } catch { return 0; }
        }

        private static double JDbl(JToken t, double fallback)
        {
            if (t == null || t.Type == JTokenType.Null) return fallback;
            try { return t.ToObject<double>(); } catch { return fallback; }
        }

        private static string ModeLabelTr(string m) => m switch
        {
            "semi_auto" => "YARI OTOMATİK",
            "full_auto" => "TAM OTOMATİK",
            "manual" => "MANUEL",
            _ => m
        };

        // Sartname vocabulary, not the model's internal class names.
        private static string FamilyLabelTr(string f) => f switch
        {
            "f16" => "Savaş Uçağı",
            "roket" => "Balistik Füze",
            "helikopter" => "Helikopter",
            "drone" => "Mini/Mikro İHA",
            "balon" => "Balon",
            _ => f
        };

        // ══════════════════════════════════════════════════════════════════
        //  Small UI helpers
        // ══════════════════════════════════════════════════════════════════
        private static TextBlock Txt(string text, Brush brush, double size = 12, bool bold = false)
        {
            return new TextBlock
            {
                Text = text,
                Foreground = brush,
                FontFamily = FF,
                FontSize = size,
                FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        private static TextBlock SectionHead(string text)
        {
            var t = Txt(text, Brushes.White, 12, true);
            t.Margin = new Thickness(0, 10, 0, 6);
            return t;
        }

        private Button MakeV2Button(string content, double width, RoutedEventHandler handler)
        {
            var b = new Button
            {
                Content = content,
                Width = width,
                Background = BrBtn,
                Foreground = Brushes.White,
                FontFamily = FF,
                FontSize = 12,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 0, 6, 6)
            };
            b.Click += handler;
            return b;
        }
    }
}
