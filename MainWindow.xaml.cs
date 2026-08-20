using System;
using Timer = System.Timers.Timer;
using WpfControls = System.Windows.Controls;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.ComponentModel; // Required for CancelEventArgs
using System.Windows.Interop;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using OpenCvSharp.WpfExtensions;
using System.Threading;
using System.Windows.Threading;
using System.Collections.Generic;
using System.IO.Packaging;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Linq;
using Newtonsoft.Json.Linq;
using OpenCvSharp.Extensions;
using System.Windows.Input; // Required for MouseButtonEventArgs
using WebSocketSharp;



namespace HSS_GUI_Real_Data_with_ROS2
{

    public partial class MainWindow : System.Windows.Window
    {
        private Random random;

        private ErrorPlotWindow errorPlotWindow;
        private V2ControlWindow v2Window;

        // ✅ ROS Initialization Section
        private RosBridgeClient ros;
        //private string rosbridgeIP = "192.168.137.7"; // Raspberry pi
        private string rosbridgeIP = "192.168.100.1";   // Jetson, direct Ethernet
        private System.Windows.Threading.Dispatcher dispatcher;

        private WebSocket imageWs;
        // Set when the window is closing, so the reconnect loop stops instead
        // of resurrecting a socket for a window that no longer exists.
        private bool imageStreamStopping = false;
        // Guards against several reconnect threads stacking up: OnClose and
        // OnError both fire on a single failure, and each would start one.
        private bool imageReconnecting = false;

        public MainWindow()
        {
            InitializeComponent();
            SetupMovementTimer();
            dispatcher = Application.Current.Dispatcher;
            InitializeRosBridge();
            InitializeImageStream();

            // manualRotateTimer and elevationTimer used to live here. They were
            // V1 leftovers that moved the dial locally to fake turret motion.
            // Neither was ever started -- the dial is driven by real telemetry
            // from /gun/current_direction and /gun/elevation_angle -- so they
            // were dead objects rebuilt on every launch. Removed.



            // The timer is created ONCE, by SetupMovementTimer() at the top of
            // this constructor, and is deliberately NOT started here. It runs
            // only while a jog control is held; UpdateMovementTimer() starts
            // and stops it. Previously a second timer was built at this point,
            // discarding the first, and started unconditionally -- so the GUI
            // published /navigation/cmd_vel at 20 Hz from launch onwards.
            movementSpeed = MovementSpeedSlider.Value;

            // Everything is built and ROS is up: from here a Checked event is
            // a real operator action, not our own initialisation.
            //
            // We deliberately do NOT publish "manual" here. The backend already
            // boots in manual (D19), and if the operator restarts the GUI while
            // the system is running, publishing on startup would silently
            // change its mode. In Stage C we will instead read the real mode
            // from /engagement/status and move the dot to match.
            suppressModeEvents = false;
        }

        private void InitializeRosBridge()
        {
            ros = new RosBridgeClient(rosbridgeIP);

            // Subscriptions
           // ros.Subscribe("/camera/image_base64", CameraCallback);
            ros.Subscribe("/system/status", StatusCallback);
            ros.Subscribe("/target/range", RangeCallback);
            ros.Subscribe("/gun/current_direction", CurrentDirectionCallback);
            ros.Subscribe("/gun/elevation_angle", ElevationAngleCallback);
            ros.Subscribe("/system/logs", LogCallback);
            ros.Subscribe("/image_processed_base64", CameraCallback);
            //ros.Subscribe("/target_detection_raw", OnDetectionsReceived);
            ros.Subscribe("/system/status/system", OnSystemStatusReceived);
            ros.Subscribe("/system/status/motor", OnMotorStatusReceived);
            ros.Subscribe("/system/status/connection", OnConnectionStatusReceived);
            ros.Subscribe("/vision/error", VisionErrorCallback);



            Console.WriteLine("✅ ROS connection initialized and subscriptions active.");
        }

        private void InitializeImageStream()
        {
            imageWs = new WebSocket($"ws://{rosbridgeIP}:8765");

            imageWs.OnMessage += (s, e) =>
            {
                try
                {
                    // The V2 perception node sends base64 JPEG as TEXT. If a
                    // binary frame or a partial message arrives, skip it
                    // rather than throwing once per frame.
                    if (!e.IsText || string.IsNullOrEmpty(e.Data))
                        return;

                    byte[] binaryData = Convert.FromBase64String(e.Data);
                    dispatcher.Invoke(() =>
                    {
                        try
                        {
                            using var ms = new MemoryStream(binaryData);
                            using var originalBitmap = new System.Drawing.Bitmap(ms);
                            Bitmap zoomedBitmap = ApplyZoom(
                                originalBitmap,
                                zoomFactor
                            );
                            using var memStream = new MemoryStream();
                            zoomedBitmap.Save(
                                memStream,
                                System.Drawing.Imaging.ImageFormat.Bmp
                            );
                            memStream.Position = 0;
                            var bitmapImage = new BitmapImage();
                            bitmapImage.BeginInit();
                            bitmapImage.StreamSource = memStream;
                            bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
                            bitmapImage.EndInit();
                            bitmapImage.Freeze();
                            cameraPreview.Source = bitmapImage;
                            zoomedBitmap.Dispose();
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine(
                                "❌ Image render error: " + ex.Message
                            );
                        }
                    });
                }
                catch (Exception ex)
                {
                    Console.WriteLine(
                        "❌ Image decode error: " + ex.Message
                    );
                }
            };

            imageWs.OnOpen += (s, e) =>
            {
                imageReconnecting = false;
                SetVideoStatus(true, "Yayın: bağlı");
                Console.WriteLine("✅ Image stream connected");
            };

            // A dropped stream used to log to a console nobody sees and then
            // sit on the last frame forever. A frozen frame is indistinguish-
            // able from a still scene, so the operator was given no signal at
            // all that the video had died.
            imageWs.OnClose += (s, e) =>
            {
                SetVideoStatus(false, "Yayın: kesildi");
                Console.WriteLine("⚠️ Image stream disconnected");
                StartImageReconnect();
            };

            imageWs.OnError += (s, e) =>
            {
                SetVideoStatus(false, "Yayın: hata");
                Console.WriteLine("❌ Image stream error: " + e.Message);
                StartImageReconnect();
            };

            // The first connection goes through the same retry loop as every
            // later one, so starting the GUI before the Jetson is up behaves
            // identically to losing the link mid-run.
            StartImageReconnect();
        }

        /// Retries in the background until connected or the window closes.
        /// Connect() blocks, so this must never run on the UI thread.
        private void StartImageReconnect()
        {
            if (imageStreamStopping) return;
            if (imageReconnecting) return;
            imageReconnecting = true;

            new Thread(() =>
            {
                while (!imageStreamStopping
                       && imageWs != null
                       && !imageWs.IsAlive)
                {
                    SetVideoStatus(false, "Yayın: bağlanıyor…");
                    try
                    {
                        imageWs.Connect();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            "🔄 Image stream retry: " + ex.Message
                        );
                    }

                    if (imageWs != null && imageWs.IsAlive)
                        break;

                    Thread.Sleep(2000);
                }

                imageReconnecting = false;
            })
            { IsBackground = true }.Start();
        }

        /// Called from background threads, so it marshals to the UI thread.
        private void SetVideoStatus(bool ok, string text)
        {
            if (dispatcher == null) return;

            dispatcher.BeginInvoke(new Action(() =>
            {
                var brush = (System.Windows.Media.Brush)
                    Resources[ok ? "SuccessGreen" : "ErrorRed"];
                VideoStatusEllipse.Fill = brush;
                VideoStatusText.Text = text;
                VideoStatusText.Foreground = brush;
            }));
        }

        private void VisionErrorCallback(Newtonsoft.Json.Linq.JObject msg)
        {
            // /vision/error is Float32MultiArray → msg["data"] is [error_x, error_y]
            var data = msg["data"] as JArray;
            if (data == null || data.Count < 2) return;

            double ex = data[0].ToObject<double>();
            double ey = data[1].ToObject<double>();

            dispatcher.Invoke(() => errorPlotWindow?.AddError(ex, ey));
        }

        private void OpenErrorPlot_Click(object sender, RoutedEventArgs e)
        {
            if (errorPlotWindow == null)
            {
                errorPlotWindow = new ErrorPlotWindow { Owner = this };
                errorPlotWindow.Closed += (s, ev) => errorPlotWindow = null;
                errorPlotWindow.Show();
            }
            else
            {
                errorPlotWindow.Activate();   // already open → bring to front
            }
        }

        private void OpenV2Panel_Click(object sender, RoutedEventArgs e)
        {
            if (v2Window == null)
            {
                v2Window = new V2ControlWindow(ros) { Owner = this };
                v2Window.Closed += (s, ev) => v2Window = null;
                v2Window.Show();
            }
            else
            {
                v2Window.Activate();
            }
        }

        // ✅ Section 3: Range Callback
        private void RangeCallback(Newtonsoft.Json.Linq.JObject msg)
        {
            // JSON numbers always use '.' as the decimal separator. Parsing
            // with the current culture fails on a Turkish Windows, where the
            // separator is ','.
            if (float.TryParse(msg["data"]?.ToString(),
                               System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture,
                               out float range))
            {
                dispatcher.Invoke(() =>
                {
                    RangeTextBlock.Text = $"Menzil: {range:F1} m";
                });
            }
        }

        // ✅ Section 4: System Status Callback
        private void StatusCallback(Newtonsoft.Json.Linq.JObject msg)
        {
            string status = msg["data"]?.ToString();
            dispatcher.Invoke(() =>
            {
                bool isActive = status == "Aktif";

                SystemStatusText.Text = isActive ? "Aktif" : "Kapalı";
                SystemStatusText.Foreground = (System.Windows.Media.Brush)(isActive ? Resources["SuccessGreen"] : Resources["ErrorRed"]);
                SystemStatusEllipse.Fill = (System.Windows.Media.Brush)(isActive ? Resources["SuccessGreen"] : Resources["ErrorRed"]);

                ConnectionStatusText.Text = "Bağlı";
                ConnectionStatusText.Foreground = (System.Windows.Media.Brush)Resources["SuccessGreen"];
                ConnectionStatusEllipse.Fill = (System.Windows.Media.Brush)Resources["SuccessGreen"];
            });
        }


        private bool isSystemActive = true;
        private bool isConnected = true;


        private string[] sampleLogs = new string[]
        {
            "Sistem başlatıldı",
            "Kameralar bağlandı",
            "Motorlar çalışır durumda",
            "Kalibrasyon tamamlandı",
            "Hedef tespit edildi: Balon",
            "Uyarı: Hedef yasak bölgeye yaklaşıyor",
            "Hedef yok oldu",
            "Sistem duraklatıldı",
            "Bağlantı yeniden kuruldu"
        };

        private Timer directionTimer;
        private float currentAngle = 0;


        // ✅ Fire Button Click → Publish /fire/command
        //
        // /fire/command is direct fire, used in manual mode. It is NOT the same
        // as /fire/confirm, which approves a shot the system has already lined
        // up in semi-auto. Both are in the contract and both get their own
        // control; conflating them would let a manual button trigger an
        // autonomous engagement.
        //
        // The firmware refuses FIRE unless it is ARMED and not latched in
        // e-stop, so this button cannot discharge a disarmed turret. It still
        // reports failure to send, because a fire command that silently went
        // nowhere is the worst possible thing to leave unreported.
        private void FireButton_Click(object sender, RoutedEventArgs e)
        {
            if (ros == null || !ros.IsConnected)
            {
                LogMessage("ERROR", "ATEŞ komutu gönderilemedi: ROS bağlı değil");
                Console.WriteLine("❌ Fire command NOT sent: ROS not connected");
                return;
            }

            ros.Publish("/fire/command", new JObject { ["data"] = true });
            Console.WriteLine("✅ Fire command sent");
            LogMessage("FIRE", "ATEŞ komutu gönderildi");
        }


        private float directionVelocity = 0.0f; // Angular Z (Left/Right)
        private float elevationVelocity = 0.0f;  // Angular Y (Up/Down)
        private DispatcherTimer movementCmdTimer;

        private void LeftButton_Click(object sender, RoutedEventArgs e)
        {
            currentAngle = (currentAngle - 10 + 360) % 360;
            UpdateGunDirection(currentAngle);
        }

        private void RightButton_Click(object sender, RoutedEventArgs e)
        {
            currentAngle = (currentAngle + 10) % 360;
            UpdateGunDirection(currentAngle);
        }

        private void UpdateGunDirection(float angle)
        {
            currentAngle = angle;
            GunDirectionRotate.Angle = currentAngle;
            GunAngleText.Text = $"{currentAngle}°";

            double length = 100;
            double radians = (currentAngle - 90) * Math.PI / 180;

            double x = length * Math.Cos(radians);
            double y = length * Math.Sin(radians);

            Canvas.SetLeft(GunAngleText, x - 10);
            Canvas.SetTop(GunAngleText, y - 10);
        }

        // ✅ control buttons and publish

        // elevationAngle is still used -- UpdateElevationDisplay() reads it to
        // position the elevation arrow. The timers and direction counters that
        // used to sit here were removed with their dead constructor block.
        private int elevationAngle = 30; // Initial vertical angle (°)

        private double movementSpeed = 60.0;
        private double directionSign = 0;
        private double elevationSign = 0;


        // ✅ BUTTON HANDLERS
        private void LeftButton_Down(object sender, MouseButtonEventArgs e)
        {
            directionSign = -1;
            UpdateMovementTimer();
        }

        private void RightButton_Down(object sender, MouseButtonEventArgs e)
        {
            directionSign = 1;
            UpdateMovementTimer();
        }

        private void StopRotation(object sender, MouseEventArgs e)
        {
            directionSign = 0;
            UpdateMovementTimer();
        }

        private void UpButton_Down(object sender, MouseButtonEventArgs e)
        {
            elevationSign = 1;
            UpdateMovementTimer();
        }

        private void DownButton_Down(object sender, MouseButtonEventArgs e)
        {
            elevationSign = -1;
            UpdateMovementTimer();
        }

        private void StopElevation(object sender, MouseEventArgs e)
        {
            elevationSign = 0;
            UpdateMovementTimer();
        }

        private void UpdateElevationDisplay(float angle)
        {
            elevationAngle = (int)angle;  // Keep elevationAngle updated
            // Map -90 to +90 degrees to canvas Y positions (42 to 198)
            double minY = 42;
            double maxY = 198;

            double normalized = (elevationAngle + 90) / 180.0; // convert to [0,1]
            double y = minY + (1 - normalized) * (maxY - minY);

            // Adjust Y offset here
            double arrowOffset = -94;  // shift arrow upward (~half height of polygon)
            double textOffset = -5;   // small visual centering for font

            // Move both arrow and text to same Y
            Canvas.SetTop(ElevationArrow, y + arrowOffset);
            Canvas.SetTop(ElevationAngleText, y + textOffset);

            ElevationAngleText.Text = $"{elevationAngle}°";
        }

        private void LogMessage(string level, string message)
        {
            SolidColorBrush color = System.Windows.Media.Brushes.White;
            if (level.Equals("WARNING", StringComparison.OrdinalIgnoreCase))
                color = System.Windows.Media.Brushes.Yellow;
            else if (level.Equals("ERROR", StringComparison.OrdinalIgnoreCase))
                color = System.Windows.Media.Brushes.Red;
            else if (level.Equals("FIRE", StringComparison.OrdinalIgnoreCase))
                color = System.Windows.Media.Brushes.OrangeRed;

            TextBlock logEntry = new TextBlock
            {
                Text = $"{DateTime.Now:HH:mm:ss} [{level}] {message}",
                Foreground = color,
                Margin = new Thickness(5)
            };

            LogStackPanel.Children.Add(logEntry);
            if (LogStackPanel.Children.Count > 100)
                LogStackPanel.Children.RemoveAt(0);

            // Without this the operator watches the oldest 15 lines while the
            // interesting ones pile up out of sight below.
            LogScrollViewer.ScrollToEnd();
        }


        // ✅ Section 2: Camera Callback
        private void CameraCallback(Newtonsoft.Json.Linq.JObject msg)
        {
            string base64 = msg["data"]?.ToString();
            if (!string.IsNullOrEmpty(base64))
            {
                dispatcher.Invoke(() =>
                {
                    try
                    {
                        byte[] binaryData = Convert.FromBase64String(base64);
                        using var ms = new MemoryStream(binaryData);
                        using var originalBitmap = new System.Drawing.Bitmap(ms);

                        Bitmap zoomedBitmap = ApplyZoom(originalBitmap, zoomFactor);

                        // Convert to BitmapImage
                        using var memStream = new MemoryStream();
                        zoomedBitmap.Save(memStream, System.Drawing.Imaging.ImageFormat.Bmp);
                        memStream.Position = 0;

                        var bitmapImage = new BitmapImage();
                        bitmapImage.BeginInit();
                        bitmapImage.StreamSource = memStream;
                        bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
                        bitmapImage.EndInit();
                        bitmapImage.Freeze();

                        cameraPreview.Source = bitmapImage;
                        zoomedBitmap.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("❌ Camera decode/zoom error: " + ex.Message);
                    }
                });
            }
        }



        // Removed here: OperationStep, savedOperations, RefreshOperationsUI,
        // AddSampleOperation, BtnYeniEkle_Click, BtnSil_Click, AddOperation,
        // AddOperation_Click, PublishOperationCreate, ShowOperationInputPanel,
        // TextBox_GotFocus, TextBox_LostFocus, DeleteLastOperation_Click,
        // OperationSelect_Click, OperationBorder_MouseLeftButtonDown,
        // LoadOperation_Click, PublishOperationActivate, and the TargetMode enum.
        //
        // All of it drove the Operations panel, which published to
        // /operation/create and /operation/activate. Neither topic has a V2
        // subscriber, so every one of these controls was inert.

        private void MenzilCheckbox_Checked(object sender, RoutedEventArgs e)
        {
            RangeIndicator.Visibility = Visibility.Visible;
        }

        private void MenzilCheckbox_Unchecked(object sender, RoutedEventArgs e)
        {
            RangeIndicator.Visibility = Visibility.Collapsed;
        }

        private void TargetMarkersCheckbox_Checked(object sender, RoutedEventArgs e)
        {
            TargetMarkers.Visibility = Visibility.Visible;
        }

        private void TargetMarkersCheckbox_Unchecked(object sender, RoutedEventArgs e)
        {
            TargetMarkers.Visibility = Visibility.Collapsed;
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // G8: this used to reach into OperationsPanel.Children by INDEX --
            // Children[0], [1], [2] -- and attach hardcoded parameters to
            // whatever Border happened to sit at each position. Reordering the
            // XAML would have silently mismatched names to data. Gone with the
            // panel it configured.
            this.Focus();
        }


        // ✅ KEYBOARD HANDLERS - keyDown
        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.IsRepeat) return;

            switch (e.Key)
            {
                case Key.A:
                    directionSign = -1;
                    break;
                case Key.D:
                    directionSign = 1;
                    break;
                case Key.W:
                    elevationSign = 1;
                    break;
                case Key.S:
                    elevationSign = -1;
                    break;
                default:
                    return;
            }

            UpdateMovementTimer();
        }

        // ✅ Keyboard Control - KeyUp
        private void Window_KeyUp(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.A:
                case Key.D:
                    directionSign = 0;
                    break;
                case Key.W:
                case Key.S:
                    elevationSign = 0;
                    break;
                default:
                    return;
            }

            UpdateMovementTimer();
        }

        // ✅ Required Overrides (unchanged)
        protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            Window_KeyDown(this, e);
        }

        protected override void OnPreviewKeyUp(System.Windows.Input.KeyEventArgs e)
        {
            base.OnPreviewKeyUp(e);
            Window_KeyUp(this, e);
        }

        // ✅ ROS Publisher for Manual Keyboard Control
        private void PublishManualControl(string direction, bool isActive)
        {
            var manualMsg = new Newtonsoft.Json.Linq.JObject
            {
                ["direction"] = direction,
                ["is_active"] = isActive
            };
            ros.Publish("/manual/control", manualMsg);
            Console.WriteLine($"✅ /manual/control {direction}: {(isActive ? "Started" : "Stopped")}");
        }

        // ── Çalışma modu — G3 ──────────────────────────────────────────────
        // The V1 radio buttons had no handlers at all. Selecting "Tam Otomatik"
        // moved the dot and published nothing, so autonomous mode silently
        // never engaged. These publish /system/mode as a std_msgs/String.
        //
        // suppressModeEvents stops us publishing when WE set IsChecked from
        // code: at XAML startup, when a declined full-auto confirmation puts
        // the dot back, and later when we sync the buttons to the mode the
        // backend reports. Without it, every display update would echo back
        // out as a command.
        private bool suppressModeEvents = true;
        private string lastAcceptedMode = "manual";

        private void ModeRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (suppressModeEvents) return;

            var radio = sender as System.Windows.Controls.RadioButton;
            string mode = radio?.Tag as string;
            if (string.IsNullOrEmpty(mode)) return;

            // Full auto engages and fires with no operator approval, so the
            // operator approves the MODE once, here, before it is ever sent.
            if (mode == "full_auto")
            {
                var answer = System.Windows.MessageBox.Show(
                    "TAM OTOMATİK mod, operatör onayı olmadan ateş eder.\n\n" +
                    "Devam edilsin mi?",
                    "Tam Otomatik Mod",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (answer != MessageBoxResult.Yes)
                {
                    SetModeSelection(lastAcceptedMode);
                    return;
                }
            }

            // Never leave the UI showing a mode we failed to send.
            if (ros == null || !ros.IsConnected)
            {
                ModeStatusText.Text = "Gönderilen mod: — (ROS bağlı değil)";
                ModeStatusText.Foreground =
                    (System.Windows.Media.Brush)Resources["ErrorRed"];
                SetModeSelection(lastAcceptedMode);
                return;
            }

            ros.Publish("/system/mode", new JObject { ["data"] = mode });
            lastAcceptedMode = mode;

            ModeStatusText.Text = $"Gönderilen mod: {mode}";
            ModeStatusText.Foreground =
                (System.Windows.Media.Brush)Resources["TextGray"];
            LogMessage("COMMAND", $"Mod değiştirildi: {mode}");
        }

        /// Moves the radio selection without publishing anything.
        private void SetModeSelection(string mode)
        {
            suppressModeEvents = true;
            ManualRadioButton.IsChecked = mode == "manual";
            SemiAutoRadioButton.IsChecked = mode == "semi_auto";
            FullAutoRadioButton.IsChecked = mode == "full_auto";
            suppressModeEvents = false;
        }

        // DetectModeRadio_Checked removed. It toggled between a single colour
        // picker and a friend/enemy colour pair. Neither reached the backend,
        // and the friend/enemy pair encoded the balloon-colour allegiance rule
        // that the sartname contradicts.

        // DetectionModeComboBox_SelectionChanged and ApplyOperationParameters
        // removed. The first drove combo boxes that lived inside the operations
        // input panel; the second copied a saved operation's parameters into the
        // UI, including a friend/enemy colour pair that carries no meaning --
        // every balloon in this competition is red.

        // ✅ ForbiddenZoneSettings

        private bool isSettingsVisible = false;

        private void ZoneSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            isSettingsVisible = !isSettingsVisible;
            ForbiddenZonePanel.Visibility = isSettingsVisible ? Visibility.Collapsed : Visibility.Visible;
            ForbiddenZoneSettingsPanel.Visibility = isSettingsVisible ? Visibility.Visible : Visibility.Collapsed;
        }

        /// Accepts an angle typed with either decimal separator.
        /// On a Turkish Windows the current culture wants "45,5" and rejects
        /// "45.5"; an operator used to either convention should not have their
        /// input silently refused. Same bug family as G5, opposite direction:
        /// G5 was parsing machine JSON with a human culture, this is parsing
        /// human input with only one of them.
        private static bool TryParseAngle(string text, out double value)
        {
            if (double.TryParse(text,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.CurrentCulture,
                                out value))
                return true;

            return double.TryParse(text,
                                   System.Globalization.NumberStyles.Float,
                                   System.Globalization.CultureInfo.InvariantCulture,
                                   out value);
        }

        private void ApplyForbiddenZoneSettings_Click(object sender, RoutedEventArgs e)
        {
            if (TryParseAngle(FireStartAngleTextBox.Text, out double fireStart) &&
                TryParseAngle(FireEndAngleTextBox.Text, out double fireEnd) &&
                TryParseAngle(MoveStartAngleTextBox.Text, out double moveStart) &&
                TryParseAngle(MoveEndAngleTextBox.Text, out double moveEnd))
            {
                UpdateForbiddenZones(fireStart, fireEnd, moveStart, moveEnd);

                // Collapse settings panel and show forbidden zones after update
                ForbiddenZoneSettingsPanel.Visibility = Visibility.Collapsed;
                ForbiddenZonePanel.Visibility = Visibility.Visible;
                isSettingsVisible = false;


            }
            else
            {
                System.Windows.MessageBox.Show("Lütfen geçerli açılar girin.", "Hata", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void UpdateForbiddenZones(double fireStart, double fireEnd, double moveStart, double moveEnd)
        {
            PathGeometry CreateArc(double startAngle, double endAngle, double radius, bool clockwise)
            {
                double startRadians = (startAngle - 90) * Math.PI / 180;
                double endRadians = (endAngle - 90) * Math.PI / 180;

                System.Windows.Point startPoint = new System.Windows.Point(radius * Math.Cos(startRadians), radius * Math.Sin(startRadians));
                System.Windows.Point endPoint = new System.Windows.Point(radius * Math.Cos(endRadians), radius * Math.Sin(endRadians));

                double angleDiff = (endAngle - startAngle + 360) % 360;
                if (angleDiff > 180) angleDiff -= 360;

                bool isLargeArc = Math.Abs(angleDiff) > 180;


                return new PathGeometry(new[]
                {
                    new PathFigure
                    {
                        StartPoint = new System.Windows.Point(0, 0),
                        Segments = new PathSegmentCollection
                        {
                            new LineSegment(startPoint, true),
                            new ArcSegment(endPoint, new System.Windows.Size(radius, radius), 0,
                                           isLargeArc,
                                           clockwise ? SweepDirection.Clockwise : SweepDirection.Counterclockwise,
                                           true),
                            new LineSegment(new System.Windows.Point(0, 0), true)
                        }
                    }
                });
            }


            FireRestrictionPath.Data = CreateArc(fireStart, fireEnd, 123, true);
            MovementRestrictionPath.Data = CreateArc(moveStart, moveEnd, 123, true);

            // Published so the wire format is fixed and testable once the
            // backend gains a subscriber (open item V8). Nothing reads it today.
            PublishForbiddenZoneUpdate(fireStart, fireEnd, moveStart, moveEnd);

            // The dialog here used to say "Bölgeler başarıyla güncellendi" with
            // a success icon. Nothing had been updated -- no node subscribes to
            // /safety/forbidden_zones. A control that confirms a safety feature
            // it did not apply is worse than one that plainly does nothing:
            // the operator stops checking. It now reports what actually
            // happened.
            LogMessage("WARNING",
                $"Yasak bölgeler çizildi (ateş {fireStart:0.#}°-{fireEnd:0.#}°, " +
                $"hareket {moveStart:0.#}°-{moveEnd:0.#}°) — UYGULANMIYOR, arka uç desteği yok");
        }

        // ✅ PublishForbiddenZoneUpdate
        private void PublishForbiddenZoneUpdate(double fireStart, double fireEnd, double moveStart, double moveEnd)
        {
            var zone = new JObject
            {
                ["fire_start_angle"] = fireStart,
                ["fire_end_angle"] = fireEnd,
                ["move_start_angle"] = moveStart,   
                ["move_end_angle"] = moveEnd
            };
            var inner = new JObject { ["zones"] = new JArray { zone } };
            var msg = new JObject { ["data"] = inner.ToString(Newtonsoft.Json.Formatting.None) };
            ros.Publish("/safety/forbidden_zones", msg);
            Console.WriteLine("📤 /safety/forbidden_zones published (no subscriber yet, V8)");
        }

        // ✅ Section 6: Cleanup on Close
        // ✅ Section 6: Cleanup on Close
        protected override void OnClosed(EventArgs e)
        {
            // Stop the retry loop FIRST. Closing the socket raises OnClose,
            // which would otherwise start a reconnect for a dead window and
            // leave a background thread running after exit.
            imageStreamStopping = true;
            try { imageWs?.Close(); } catch { }
            imageWs = null;

            ros?.Dispose();
            base.OnClosed(e);
            Console.WriteLine("✅ Application closed and ROS connection terminated.");
        }

        private void CurrentDirectionCallback(Newtonsoft.Json.Linq.JObject msg)
        {
            var angle = msg["data"]?.ToObject<float>() ?? 0f;
            dispatcher.Invoke(() =>
            {
                UpdateGunDirection(angle);
                errorPlotWindow?.AddYaw(angle);     // ← add this
            });
        }

        private void ElevationAngleCallback(Newtonsoft.Json.Linq.JObject msg)
        {
            var angle = msg["data"]?.ToObject<float>() ?? 0f;
            dispatcher.Invoke(() =>
            {
                UpdateElevationDisplay(angle);
                errorPlotWindow?.AddPitch(angle);   // ← add this
            });
        }

        // Remembers the last logged command so a 20 Hz jog logs once, not 20
        // times a second. RosBridgeClient also prints every publish, so while
        // jogging the console still shows the traffic -- this only stops
        // MainWindow adding a second identical line to it.
        private float lastLoggedDirection = float.NaN;
        private float lastLoggedElevation = float.NaN;

        private void PublishCmdVel()
        {
            if (ros == null || !ros.IsConnected)
            {
                if (lastLoggedDirection != 0 || lastLoggedElevation != 0)
                {
                    Console.WriteLine("❌ ROS not connected. Skipping cmd_vel.");
                    lastLoggedDirection = 0;
                    lastLoggedElevation = 0;
                }
                return;
            }

            var msg = new Newtonsoft.Json.Linq.JObject
            {
                ["linear"] = new Newtonsoft.Json.Linq.JObject
                {
                    ["x"] = 0,
                    ["y"] = 0,
                    ["z"] = 0,
                },
                ["angular"] = new Newtonsoft.Json.Linq.JObject
                {
                    ["x"] = 0,
                    ["y"] = elevationVelocity,  // up/down   -- only the SIGN is used
                    ["z"] = directionVelocity   // left/right -- only the SIGN is used
                }
            };
            ros.Publish("/navigation/cmd_vel", msg);

            if (directionVelocity != lastLoggedDirection
                || elevationVelocity != lastLoggedElevation)
            {
                Console.WriteLine(
                    $"✅ /navigation/cmd_vel → yaw {Math.Sign(directionVelocity)} " +
                    $"pitch {Math.Sign(elevationVelocity)}");
                lastLoggedDirection = directionVelocity;
                lastLoggedElevation = elevationVelocity;
            }
        }


        // ✅ Movement Timer Setup
        //
        // The ONLY place movementCmdTimer is constructed. Called once from the
        // constructor. It is not started here -- UpdateMovementTimer() owns
        // starting and stopping it, so the GUI publishes cmd_vel only while an
        // operator is actually holding a jog control.
        private void SetupMovementTimer()
        {
            if (movementCmdTimer != null) return;   // never build a second one

            movementCmdTimer = new DispatcherTimer();
            movementCmdTimer.Interval = TimeSpan.FromMilliseconds(50); // 20 Hz
            movementCmdTimer.Tick += (s, e) => PublishCmdVel();
        }

        // ✅ Movement Timer Start/Stop Helpers  
        private void UpdateMovementTimer()
        {
            directionVelocity = (float)(directionSign * movementSpeed);
            elevationVelocity = (float)(elevationSign * movementSpeed);

            if (movementCmdTimer == null)
            {
                Console.WriteLine("❌ Movement timer not initialized yet. Skipping start/stop.");
                return;
            }

            if (directionVelocity != 0 || elevationVelocity != 0)
            {
                if (!movementCmdTimer.IsEnabled)
                    movementCmdTimer.Start();
            }
            else
            {
                if (movementCmdTimer.IsEnabled)
                {
                    movementCmdTimer.Stop();
                    PublishCmdVel(); // send zero velocity immediately
                }
            }
        }

        private void LogCallback(JObject msg)
        {
            try
            {
                string raw = msg["data"]?.ToString();
                if (string.IsNullOrEmpty(raw)) return;

                JObject inner = JObject.Parse(raw);
                string level = inner["level"]?.ToString() ?? "INFO";
                string content = inner["content"]?.ToString() ?? "";

                if (!string.IsNullOrEmpty(content))
                {
                    Dispatcher.Invoke(() => LogMessage(level, content));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("❌ Log parse error: " + ex.Message);
            }
        }

        // isTrackingActive, TrackButton_Click and TrackButtonFunctions removed
        // with the Takip Et button. They published /system/track_command, a V1
        // topic with no V2 subscriber.

        private void MovementSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            movementSpeed = MovementSpeedSlider.Value;
            UpdateMovementTimer();
        }

        private bool emergencyActive = false;
        private void EmergencyStopButton_Released(object sender, RoutedEventArgs e)
        {
            if (ros == null || !ros.IsConnected)
            {
                Console.WriteLine("❌ ROS not connected. Cannot send emergency stop.");
                return;
            }
            // E-stop LATCHES. Pressing it again must never release it -- clearing
            // requires the deliberate reset in the V2 panel, and the firmware also
            // refuses to clear while the physical button is still pressed.
            emergencyActive = true;
            ros.Publish("/system/emergency_stop", new JObject { ["data"] = true });
            Console.WriteLine($"🛑 Emergency stop set to: {emergencyActive}");
            EmergencyStopButton.Background = emergencyActive
                ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 50, 50))
                : new SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 240, 240));
        }

        // SensitivitySlider_ValueChanged removed. It published an integer
        // 50..300 to /processing/sensitivity, a V1 topic with no V2 subscriber.
        // The replacement is a detection confidence slider on
        // /perception/config, whose "confidence" key takes 0.01..0.99 -- a
        // different topic, a different range, and a different meaning, so
        // rewiring this one in place would have been misleading.
        //
        // It also published on every ValueChanged, which fires continuously
        // during a drag. The replacement publishes on release only.}

        private void OnSystemStatusReceived(JToken message)
        {
            bool emergencyActive = message["data"]?.ToObject<bool>() ?? false;

            Dispatcher.BeginInvoke(() =>
            {
                SystemStatusIndicator.Fill = emergencyActive ? (System.Windows.Media.Brush)Resources["SuccessGreen"] : System.Windows.Media.Brushes.Red;
                SystemStatusText.Text = emergencyActive ? "Aktif" : "Durdu";
                SystemStatusText_2.Text = emergencyActive ? "Aktif" : "Pasif";
                SystemStatusText_2.Foreground = (SolidColorBrush)FindResource(emergencyActive ? "SuccessGreen" : "ErrorRed");
                SystemStatusEllipse.Fill = (SolidColorBrush)FindResource(emergencyActive ? "SuccessGreen" : "ErrorRed");
            });
        }

        private void OnMotorStatusReceived(JToken message)
        {
            bool motorActive = message["data"]?.ToObject<bool>() ?? false;

            Dispatcher.Invoke(() =>
            {
                MotorStatusIndicator.Fill = motorActive ? (System.Windows.Media.Brush)Resources["SuccessGreen"] : System.Windows.Media.Brushes.Gray;
                MotorStatusText.Text = motorActive ? "Çalışıyor" : "Bekliyor";
            });
        }

        private void OnConnectionStatusReceived(JToken message)
        {
            bool connected = message["data"]?.ToObject<bool>() ?? false;

            Dispatcher.Invoke(() =>
            {
                ConnectionStatusIndicator.Fill = connected ? (System.Windows.Media.Brush)Resources["SuccessGreen"] : System.Windows.Media.Brushes.Red;
                ConnectionStatusText.Text = connected ? "Bağlı" : "Bağlantı Yok";
                ConnectionStatusText_2.Text = connected ? "Bağlı" : "Kesildi";
                ConnectionStatusText_2.Foreground = (SolidColorBrush)FindResource(connected ? "SuccessGreen" : "ErrorRed");
                ConnectionStatusEllipse.Fill = (SolidColorBrush)FindResource(connected ? "SuccessGreen" : "ErrorRed");
            });
        }

        private bool isZoomedIn = false;
        private double zoomFactor = 1.0;

        private void ZoomToggleButton_Click(object sender, RoutedEventArgs e)
        {
            isZoomedIn = !isZoomedIn;
            zoomFactor = isZoomedIn ? 2.0 : 1.0;

            // Visual indicator
            if (isZoomedIn)
            {
                ZoomToggleButton.BorderBrush = System.Windows.Media.Brushes.LimeGreen;
                ZoomToggleButton.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(50, 60, 50));
            }
            else
            {
                ZoomToggleButton.BorderBrush = (SolidColorBrush)(new BrushConverter().ConvertFrom("#2A2B30"));
                ZoomToggleButton.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(42, 43, 48)); // original color
            }
        }

        private Bitmap ApplyZoom(Bitmap original, double zoomFactor)
        {
            if (zoomFactor == 1.0) return new Bitmap(original);

            int width = original.Width;
            int height = original.Height;
            int newWidth = (int)(width / zoomFactor);
            int newHeight = (int)(height / zoomFactor);

            int x = (width - newWidth) / 2;
            int y = (height - newHeight) / 2;

            System.Drawing.Rectangle cropRect = new System.Drawing.Rectangle(x, y, newWidth, newHeight);
            System.Drawing.Bitmap cropped = original.Clone(cropRect, original.PixelFormat);
            System.Drawing.Bitmap resized = new System.Drawing.Bitmap(width, height);

            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(resized))
            {
                g.DrawImage(cropped, 0, 0, width, height);
            }

            cropped.Dispose();
            return resized;
        }


    }
}
