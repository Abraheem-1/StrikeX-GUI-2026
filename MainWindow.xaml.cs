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
    public class OperationData
    {
        public string Mode { get; set; }
        public string DetectionMode { get; set; }
        public string Target { get; set; }
        public string Color { get; set; } // for Normal mode
        public string FriendColor { get; set; } // for Dost
        public string EnemyColor { get; set; } // for Düşman
    }


    public partial class MainWindow : System.Windows.Window
    {
        private Random random;

        private Dictionary<string, OperationData> operationsData = new Dictionary<string, OperationData>();

        // ✅ ROS Initialization Section
        private RosBridgeClient ros;
        private string rosbridgeIP = "192.168.137.7";
        private System.Windows.Threading.Dispatcher dispatcher;

        private WebSocket imageWs;

        public MainWindow()
        {
            InitializeComponent();
            SetupMovementTimer();
            dispatcher = Application.Current.Dispatcher;
            InitializeRosBridge();
            InitializeImageStream();

            // manual rotation left and right timer setup here:
            manualRotateTimer = new DispatcherTimer();
            manualRotateTimer.Interval = TimeSpan.FromMilliseconds(50);
            manualRotateTimer.Tick += (s, e) =>
            {
                currentAngle = (currentAngle + 3 * manualRotateDirection + 360) % 360;
                UpdateGunDirection(currentAngle);
            };

            // manual rotation up and down timer setup here:
            elevationTimer = new DispatcherTimer();
            elevationTimer.Interval = TimeSpan.FromMilliseconds(50);
            elevationTimer.Tick += (s, e) =>
            {
                elevationAngle = Math.Clamp(elevationAngle + 1 * elevationDirection, -90, 90);
                UpdateElevationDisplay(elevationAngle);
            };

           
            // Call AFTER components are loaded
            this.Loaded += (s, e) => DetectModeRadio_Checked(null, null);
            // Delay until UI fully loads
            this.Loaded += (s, e) => DetectionModeComboBox_SelectionChanged(null, null);;

            movementCmdTimer = new DispatcherTimer();
            movementCmdTimer.Interval = TimeSpan.FromMilliseconds(50); // 20 Hz
            movementCmdTimer.Tick += (s, e) => PublishCmdVel();
            movementCmdTimer.Start();

            movementSpeed = MovementSpeedSlider.Value;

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



            Console.WriteLine("✅ ROS connection initialized and subscriptions active.");
        }

        private void InitializeImageStream()
        {
            imageWs = new WebSocket("ws://localhost:8765");

            imageWs.OnMessage += (s, e) =>
            {
                try
                {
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
                Console.WriteLine("✅ Image stream connected");

            imageWs.OnClose += (s, e) =>
                Console.WriteLine("⚠️ Image stream disconnected");

            imageWs.OnError += (s, e) =>
                Console.WriteLine("❌ Image stream error: " + e.Message);

            imageWs.Connect();
        }

        // ✅ Section 3: Range Callback
        private void RangeCallback(Newtonsoft.Json.Linq.JObject msg)
        {
            if (float.TryParse(msg["data"]?.ToString(), out float range))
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


        // ✅ Section 5: Fire Button Click → Publish /fire/command
        private void FireButton_Click(object sender, RoutedEventArgs e)
        {
            var fireMsg = new Newtonsoft.Json.Linq.JObject { ["data"] = true };
            ros.Publish("/fire/command", fireMsg);

            Console.WriteLine("✅ Fire command sent");

            if (isTrackingActive)
            {
                isTrackingActive = false;
                TrackButtonFunctions(isTrackingActive);
            }

            // Optional log feedback in your UI
            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            var logEntry = new System.Windows.Controls.TextBlock
            {
                Text = $"[{timestamp}] [COMMAND]: FIRE",
                Style = (Style)Resources["LogTextStyle"],
                Margin = new Thickness(0, 0, 0, 5),
                Foreground = (System.Windows.Media.Brush)Resources["ErrorRed"]
            };
            LogStackPanel.Children.Add(logEntry);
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

        private DispatcherTimer manualRotateTimer;
        private int manualRotateDirection = 0; // -1 for left, +1 for right

        // ✅ control buttons and publish

        private DispatcherTimer elevationTimer;
        private int elevationDirection = 0; // +1 = up, -1 = down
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

            TextBlock logEntry = new TextBlock
            {
                Text = $"{DateTime.Now:HH:mm:ss} [{level}] {message}",
                Foreground = color,
                Margin = new Thickness(5)
            };

            LogStackPanel.Children.Add(logEntry);
            if (LogStackPanel.Children.Count > 100)
                LogStackPanel.Children.RemoveAt(0);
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



        private List<OperationStep> savedOperations = new();

        public class OperationStep
        {
            public string Name { get; set; }
            public bool IsActive { get; set; }
            public Action ActionToExecute { get; set; } // what this step does
        }

        private void RefreshOperationsUI()
        {
            OperationsPanel.Children.Clear();

            foreach (var op in savedOperations)
            {
                var grid = new Grid { Margin = new Thickness(5) };

                var label = new TextBlock
                {
                    Text = op.Name,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(5)
                };

                var toggle = new WpfControls.Button
                {
                    Content = op.IsActive ? "AKTİF" : "PASİF",
                    Background = op.IsActive ? System.Windows.Media.Brushes.Green : System.Windows.Media.Brushes.Gray,
                    Margin = new Thickness(5)
                };

                toggle.Click += (s, e) =>
                {
                    op.IsActive = !op.IsActive;
                    toggle.Content = op.IsActive ? "AKTİF" : "PASİF";
                    toggle.Background = op.IsActive ? System.Windows.Media.Brushes.Green : System.Windows.Media.Brushes.Gray;

                    if (op.IsActive)
                        op.ActionToExecute?.Invoke();
                };

                grid.Children.Add(label);
                grid.Children.Add(toggle);
                OperationsPanel.Children.Add(grid);
            }
        }

        enum TargetMode { RedOnly, BlueOnly, All } // example
        TargetMode currentTargetMode = TargetMode.RedOnly;
        private void AddSampleOperation()
        {
            savedOperations.Add(new OperationStep
            {
                Name = "1.Aşama: Balon Rengi Ayırılmaksızın",
                IsActive = false,
                ActionToExecute = () =>
                {
                    LogMessage("NORMAL", "🎯 Operasyon 1 aktif: Her renk balon hedefleniyor.");
                    // e.g., switch detection mode to ANY color
                    currentTargetMode = TargetMode.All;
                }
            });

            RefreshOperationsUI();
        }

        private void BtnYeniEkle_Click(object sender, RoutedEventArgs e)
        {
            AddSampleOperation();
        }

        private void BtnSil_Click(object sender, RoutedEventArgs e)
        {
            if (savedOperations.Count > 0)
                savedOperations.RemoveAt(savedOperations.Count - 1);

            RefreshOperationsUI();
        }

        private void AddOperation(string title, bool isActive)
        {
            var border = new Border
            {
                Background = new SolidColorBrush(isActive ? System.Windows.Media.Color.FromRgb(42, 53, 88) : System.Windows.Media.Color.FromRgb(42, 43, 48)),
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(0, 0, 0, 5)
            };

            var grid = new Grid();

            if (isActive)
            {
                var leftBar = new System.Windows.Shapes.Rectangle
                {
                    Width = 5,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                    Fill = System.Windows.Media.Brushes.LimeGreen
                };
                grid.Children.Add(leftBar);
            }

            var titleText = new TextBlock
            {
                Text = title,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(15, 5, 80, 5),
                Foreground = System.Windows.Media.Brushes.White
            };
            grid.Children.Add(titleText);

            var button = new WpfControls.Button
            {
                Content = isActive ? "AKTİF" : "Yükle",
                Width = 60,
                Height = 20,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 2, 10, 2),
                Background = new LinearGradientBrush(Colors.Blue, Colors.DarkBlue, 45),
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 11,
                BorderThickness = new Thickness(0)
            };

            grid.Children.Add(button);
            border.Child = grid;
            OperationsPanel.Children.Add(border);
        }

        // ✅ AddOperation_Click with publishing
        private void AddOperation_Click(object sender, RoutedEventArgs e)
        {
            // Get input values from the Operation Input Panel
            string operationName = OperationNameTextBox.Text.Trim();
            string mode = (ModeComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
            string detectionMode = (DetectionModeComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
            string target = (TargetComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();

            // Validate operation name
            if (string.IsNullOrEmpty(operationName))
            {
                System.Windows.MessageBox.Show("Lütfen operasyon adı girin.", "Uyarı", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Detect selected colors
            string color = (ColorComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
            string friendColor = (FriendColorInputComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
            string enemyColor = (EnemyColorInputComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();

            // Prepare operation data
            var operationData = new OperationData
            {
                Mode = mode,
                DetectionMode = detectionMode,
                Target = target,
                Color = color,
                FriendColor = friendColor,
                EnemyColor = enemyColor
            };

            // Save operation data to dictionary
            operationsData[operationName] = operationData;


            // ✅ ROS Publishing
            PublishOperationCreate(operationName, operationData);

            // Create UI element for the operation
            var operationBorder = new Border
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(42, 43, 48)),
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(0, 0, 0, 5)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var greenIndicator = new Border
            {
                Background = System.Windows.Media.Brushes.LimeGreen,
                Visibility = Visibility.Collapsed
            };
            Grid.SetColumn(greenIndicator, 0);
            grid.Children.Add(greenIndicator);

            var nameText = new TextBlock
            {
                Text = operationName,
                Style = (Style)FindResource("NormalTextStyle"),
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(15, 5, 80, 5)
            };
            Grid.SetColumn(nameText, 1);
            grid.Children.Add(nameText);

            var loadButton = new WpfControls.Button
            {
                Content = "Yükle",
                Width = 60,
                Height = 20,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 2, 10, 2),
                Background = (System.Windows.Media.Brush)FindResource("ButtonGradient"),
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 11,
                BorderThickness = new Thickness(0),
                Tag = new Tuple<Border, OperationData>(operationBorder, operationData)
            };
            Grid.SetColumn(loadButton, 2);
            loadButton.Click += LoadOperation_Click;
            grid.Children.Add(loadButton);

            operationBorder.Tag = greenIndicator;
            operationBorder.Child = grid;
            operationBorder.MouseLeftButtonDown += OperationBorder_MouseLeftButtonDown;
            OperationsPanel.Children.Add(operationBorder);

            // Reset input fields
            OperationNameTextBox.Text = "";
            ModeComboBox.SelectedIndex = 0;
            DetectionModeComboBox.SelectedIndex = 0;
            TargetComboBox.SelectedIndex = 0;
            ColorComboBox.SelectedIndex = 0;
            FriendColorInputComboBox.SelectedIndex = 0;
            EnemyColorInputComboBox.SelectedIndex = 0;
            OperationNameHint.Visibility = Visibility.Visible;

            // Toggle UI visibility
            OperationInputPanel.Visibility = Visibility.Collapsed;
            OperationButtonsPanel.Visibility = Visibility.Visible;
        }

        private void PublishOperationCreate(string operationName, OperationData data)
        {
            var inner = new JObject
            {
                ["name"] = operationName,
                ["mode"] = data.Mode ?? "",
                ["detection_mode"] = data.DetectionMode ?? "",
                ["target"] = data.Target ?? "",
                ["color"] = data.Color ?? "",
                ["friend_color"] = data.FriendColor ?? "",
                ["enemy_color"] = data.EnemyColor ?? ""
            };
            var msg = new JObject { ["data"] = inner.ToString(Newtonsoft.Json.Formatting.None) };
            ros.Publish("/operation/create", msg);
            Console.WriteLine($"✅ Published /operation/create → {operationName}");
        }

        private void ShowOperationInputPanel(object sender, RoutedEventArgs e)
        {
            OperationInputPanel.Visibility = Visibility.Visible;
            OperationButtonsPanel.Visibility = Visibility.Collapsed; // hide buttons
        }

        private void TextBox_GotFocus(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(OperationNameTextBox.Text))
                OperationNameHint.Visibility = Visibility.Collapsed;
        }

        private void TextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(OperationNameTextBox.Text))
                OperationNameHint.Visibility = Visibility.Visible;
        }

        private void DeleteLastOperation_Click(object sender, RoutedEventArgs e)
        {
            if (selectedOperation != null)
            {
                OperationsPanel.Children.Remove(selectedOperation);
                selectedOperation = null;
            }
            else
            {
                System.Windows.MessageBox.Show("Lütfen silmek istediğiniz bir operasyonu seçin.", "Uyarı", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }


        private Border selectedOperation = null;

        private void OperationSelect_Click(object sender, RoutedEventArgs e)
        {
            if (sender is WpfControls.Button button && button.Tag is Border operation)
            {
                // Reset previous selection color if any
                if (selectedOperation != null)
                    selectedOperation.BorderBrush = null;

                // Mark current selection
                selectedOperation = operation;
                selectedOperation.BorderBrush = System.Windows.Media.Brushes.Orange;
                selectedOperation.BorderThickness = new Thickness(2);
            }
        }

        private DateTime lastClickTime = DateTime.MinValue;

        private void OperationBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2 && sender is Border clickedBorder)
            {
                // Clear previous selection
                if (selectedOperation != null)
                    selectedOperation.BorderBrush = null;

                // Set new selection
                selectedOperation = clickedBorder;
                selectedOperation.BorderBrush = System.Windows.Media.Brushes.Orange;
                selectedOperation.BorderThickness = new Thickness(2);
            }
        }

        private Border activeOperationBorder = null;

        // ✅ LoadOperation_Click and published
        private void LoadOperation_Click(object sender, RoutedEventArgs e)
        {
            // 1) Reset visuals for the previously active operation
            if (activeOperationBorder != null && activeOperationBorder.Child is Grid previousGrid)
            {
                // remove old left-bar indicator
                var oldBar = previousGrid.Children
                    .OfType<System.Windows.Shapes.Rectangle>()
                    .FirstOrDefault(r => r.Width == 5 && r.HorizontalAlignment == System.Windows.HorizontalAlignment.Left);
                if (oldBar != null)
                    previousGrid.Children.Remove(oldBar);

                // reset text & button
                var prevText = previousGrid.Children.OfType<TextBlock>().FirstOrDefault();
                var prevBtn = previousGrid.Children.OfType<WpfControls.Button>().FirstOrDefault();
                if (prevText != null)
                {
                    prevText.Background = System.Windows.Media.Brushes.Transparent;
                    prevText.Foreground = System.Windows.Media.Brushes.White;
                }
                if (prevBtn != null)
                {
                    prevBtn.Content = "Yükle";
                    prevBtn.Background = (System.Windows.Media.Brush)FindResource("ButtonGradient");
                }

                // hide previous green bar
                if (activeOperationBorder.Tag is Border prevGreenBar)
                    prevGreenBar.Visibility = Visibility.Collapsed;
            }

            // 2) Activate the new operation
            if (sender is WpfControls.Button btn
                && btn.Parent is Grid grid
                && grid.Parent is Border newBorder)
            {
                activeOperationBorder = newBorder;

                // reset text color
                var newText = grid.Children.OfType<TextBlock>().FirstOrDefault();
                if (newText != null)
                {
                    newText.Background = System.Windows.Media.Brushes.Transparent;
                    newText.Foreground = System.Windows.Media.Brushes.White;
                }

                // update button
                btn.Content = "AKTİF";
                btn.Background = System.Windows.Media.Brushes.DarkBlue;

                // show green bar
                if (newBorder.Tag is Border greenBar)
                    greenBar.Visibility = Visibility.Visible;

                // 3) Transfer operation parameters to the system panel
                string operationName = newText?.Text;
                if (!string.IsNullOrEmpty(operationName)
                    && operationsData.TryGetValue(operationName, out var data))
                {
                    System.Diagnostics.Debug.WriteLine("Your debug message here");
                    ApplyOperationParameters(data);
                    PublishOperationActivate(operationName, data);
                }
            }
        }

        private void PublishOperationActivate(string operationName, OperationData data)
        {
            var inner = new JObject
            {
                ["name"] = operationName,
                ["operation_mode"] = data.Mode ?? "",
                ["detection_mode"] = data.DetectionMode ?? "",
                ["target"] = data.Target ?? "",
                ["color"] = data.Color ?? "",
                ["friend_color"] = data.FriendColor ?? "",
                ["enemy_color"] = data.EnemyColor ?? ""
            };
            var msg = new JObject { ["data"] = inner.ToString(Newtonsoft.Json.Formatting.None) };
            ros.Publish("/operation/activate", msg);
            Console.WriteLine($"✅ Published /operation/activate → {operationName}");
        }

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
            this.Focus();

            // Hardcoded Operation 1
            if (OperationsPanel.Children.Count > 0)
            {
                var opBorder = (Border)OperationsPanel.Children[0];
                var grid = (Grid)opBorder.Child;
                var loadBtn = grid.Children.OfType<WpfControls.Button>().FirstOrDefault();
                var opName = grid.Children.OfType<TextBlock>().FirstOrDefault()?.Text;

                var data = new OperationData
                {
                    Mode = "Manuel",
                    DetectionMode = "Normal",
                    Target = "balon",
                    Color = "kirmizi",
                    FriendColor = "mavi",
                    EnemyColor = "kirmizi"
                };

                operationsData[opName] = data;
                loadBtn.Tag = new Tuple<Border, OperationData>(opBorder, data);
            }

            // Hardcoded Operation 2
            if (OperationsPanel.Children.Count > 1)
            {
                var opBorder = (Border)OperationsPanel.Children[1];
                var grid = (Grid)opBorder.Child;
                var loadBtn = grid.Children.OfType<WpfControls.Button>().FirstOrDefault();
                var opName = grid.Children.OfType<TextBlock>().FirstOrDefault()?.Text;

                var data = new OperationData
                {
                    Mode = "Yari Otomatik",
                    DetectionMode = "Dost-Dusman",
                    Target = "daire",
                    Color = "mavi",
                    FriendColor = "yesil",
                    EnemyColor = "kirmizi"
                };

                operationsData[opName] = data;
                loadBtn.Tag = new Tuple<Border, OperationData>(opBorder, data);
            }

            // Hardcoded Operation 3
            if (OperationsPanel.Children.Count > 2)
            {
                var opBorder = (Border)OperationsPanel.Children[2];
                var grid = (Grid)opBorder.Child;
                var loadBtn = grid.Children.OfType<WpfControls.Button>().FirstOrDefault();
                var opName = grid.Children.OfType<TextBlock>().FirstOrDefault()?.Text;

                var data = new OperationData
                {
                    Mode = "Tam Otomatik",
                    DetectionMode = "Normal",
                    Target = "Hedef Tanimlanmasi",
                    Color = "mavi",
                    FriendColor = "kirmizi",
                    EnemyColor = "mavi"
                };

                operationsData[opName] = data;
                loadBtn.Tag = new Tuple<Border, OperationData>(opBorder, data);
            }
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
        private void DetectModeRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (NormalColorPanel == null || DustEnemyColorPanel == null)
                return; // UI not ready yet

            if (NormalModeRadio.IsChecked == true)
            {
                NormalColorPanel.Visibility = Visibility.Visible;
                DustEnemyColorPanel.Visibility = Visibility.Collapsed;
            }
            else if (DustEnemyModeRadio.IsChecked == true)
            {
                NormalColorPanel.Visibility = Visibility.Collapsed;
                DustEnemyColorPanel.Visibility = Visibility.Visible;
            }
        }

        private void DetectionModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {

            // Avoid crash during early load
            if (ColorComboBox == null || FriendandEnemyColorInputPanel == null || DetectionModeComboBox == null)
                return;

            string selectedMode = (DetectionModeComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();

            if (selectedMode == "Dost-Düşman")
            {
                ColorComboBox.Visibility = Visibility.Collapsed;
                FriendandEnemyColorInputPanel.Visibility = Visibility.Visible;
            }
            else // Normal or any other fallback
            {
                ColorComboBox.Visibility = Visibility.Visible;
                FriendandEnemyColorInputPanel.Visibility = Visibility.Collapsed;
            }
        }

        private void ApplyOperationParameters(OperationData data)
        {
            // 1. Set the Mode radio buttons
            ManualRadioButton.IsChecked = data.Mode == "Manuel";
            SemiAutoRadioButton.IsChecked = data.Mode == "Yarı-Otomatik";
            FullAutoRadioButton.IsChecked = data.Mode == "Tam Otomatik";

            // 2. Set Detection Mode (Normal or Dost-Düşman)
            if (data.DetectionMode == "Dost-Düşman")
            {
                DustEnemyModeRadio.IsChecked = true;

                // Trigger visibility change manually (in case it's handled in event)
                ColorComboBox.Visibility = Visibility.Collapsed;
                DustEnemyColorPanel.Visibility = Visibility.Visible;

                // Set Dust (Friend) color
                var friendItem = DustColorComboBox.Items
                    .OfType<ComboBoxItem>()
                    .FirstOrDefault(i => (string)i.Content == data.FriendColor?.Trim());
                if (friendItem != null)
                    DustColorComboBox.SelectedItem = friendItem;

                // Set Düşman (Enemy) color
                var enemyItem = EnemyColorComboBox.Items
                    .OfType<ComboBoxItem>()
                    .FirstOrDefault(i => (string)i.Content == data.EnemyColor?.Trim());
                if (enemyItem != null)
                    EnemyColorComboBox.SelectedItem = enemyItem;
            }
            else // Normal detection
            {
                NormalModeRadio.IsChecked = true;

                // Trigger visibility change manually
                ColorComboBox.Visibility = Visibility.Visible;
                DustEnemyColorPanel.Visibility = Visibility.Collapsed;

                var colorItem = ColorComboBox.Items
                    .OfType<ComboBoxItem>()
                    .FirstOrDefault(i => (string)i.Content == data.Color?.Trim());
                if (colorItem != null)
                    ColorComboBox.SelectedItem = colorItem;
            }

            // 3. Set Target Type
            var targetItem = TargetTypeComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => (string)i.Content == data.Target?.Trim());
            if (targetItem != null)
                TargetTypeComboBox.SelectedItem = targetItem;
        }

        // ✅ ForbiddenZoneSettings

        private bool isSettingsVisible = false;

        private void ZoneSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            isSettingsVisible = !isSettingsVisible;
            ForbiddenZonePanel.Visibility = isSettingsVisible ? Visibility.Collapsed : Visibility.Visible;
            ForbiddenZoneSettingsPanel.Visibility = isSettingsVisible ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ApplyForbiddenZoneSettings_Click(object sender, RoutedEventArgs e)
        {
            if (double.TryParse(FireStartAngleTextBox.Text, out double fireStart) &&
                double.TryParse(FireEndAngleTextBox.Text, out double fireEnd) &&
                double.TryParse(MoveStartAngleTextBox.Text, out double moveStart) &&
                double.TryParse(MoveEndAngleTextBox.Text, out double moveEnd))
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

            // ✅ ROS publish after UI update
            PublishForbiddenZoneUpdate(fireStart, fireEnd, moveStart, moveEnd);

            System.Windows.MessageBox.Show("Bölgeler başarıyla güncellendi.", "Başarılı", MessageBoxButton.OK, MessageBoxImage.Information);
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
            Console.WriteLine("✅ Published /safety/forbidden_zones");
        }

        // ✅ Section 6: Cleanup on Close
        protected override void OnClosed(EventArgs e)
        {
            ros?.Dispose();
            base.OnClosed(e);
            Console.WriteLine("✅ Application closed and ROS connection terminated.");
        }

        private void CurrentDirectionCallback(Newtonsoft.Json.Linq.JObject msg)
        {
            var angle = msg["data"]?.ToObject<float>() ?? 0f;
            dispatcher.Invoke(() => UpdateGunDirection(angle));
        }

        private void ElevationAngleCallback(Newtonsoft.Json.Linq.JObject msg)
        {
            var angle = msg["data"]?.ToObject<float>() ?? 0f;
            dispatcher.Invoke(() => UpdateElevationDisplay(angle));
        }

        private void PublishCmdVel()
        {
            if (ros == null || !ros.IsConnected)
            {
                Console.WriteLine("❌ ROS not connected. Skipping publish.");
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
                    ["y"] = elevationVelocity,  // up/down
                    ["z"] = directionVelocity   // left/right
                }
            };
            ros.Publish("/navigation/cmd_vel", msg);
            Console.WriteLine($"✅ Published /navigation/cmd_vel → dir: {directionVelocity} elev: {elevationVelocity}");
        }


        // ✅ Movement Timer Setup
        private void SetupMovementTimer()
        {
            movementCmdTimer = new DispatcherTimer();
            movementCmdTimer.Interval = TimeSpan.FromMilliseconds(50);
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

        private bool isTrackingActive = false;

        private void TrackButton_Click(object sender, RoutedEventArgs e)
        {
            isTrackingActive = !isTrackingActive;
            TrackButtonFunctions(isTrackingActive);
        }

        private void TrackButtonFunctions(bool isTrackingActive)
        {
            // Update Button Visuals
            if (isTrackingActive)
            {
                TrackButton.Content = "Takip Aktif";
                TrackButton.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 165, 0)); // Orange
            }
            else
            {
                    TrackButton.Content = "Takip Et";
                TrackButton.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(51, 153, 102)); // Original green
            }

            // Publish Tracking Command
            var trackMsg = new Newtonsoft.Json.Linq.JObject { ["data"] = isTrackingActive };
            ros.Publish("/system/track_command", trackMsg);

            Console.WriteLine($"✅ Track command sent: {isTrackingActive}");

            // Add Log to LogStackPanel
            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            var logEntry = new System.Windows.Controls.TextBlock
            {
                Text = $"[{timestamp}] [COMMAND]: TRACK = {isTrackingActive.ToString().ToUpper()}",
                Style = (Style)Resources["LogTextStyle"],
                Margin = new Thickness(0, 0, 0, 5),
                Foreground = new SolidColorBrush(Colors.Orange)
            };
            LogStackPanel.Children.Add(logEntry);
        }

        private void MovementSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            movementSpeed = MovementSpeedSlider.Value;
            UpdateMovementTimer();
        }

        private bool emergencyActive = false;
        private void EmergencyStopButton_Released(object sender, MouseButtonEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                if (ros == null || !ros.IsConnected)
                {
                    Console.WriteLine("❌ ROS not connected. Cannot send emergency stop.");
                    return;
                }

                emergencyActive = !emergencyActive;

                var stopMsg = new JObject { ["data"] = emergencyActive };
                ros.Publish("/system/emergency_stop", stopMsg);
                Console.WriteLine($"🛑 Emergency stop set to: {emergencyActive}");

                EmergencyStopButton.Background = emergencyActive
                    ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 50, 50))
                    : new SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 240, 240));
            });

            e.Handled = true;
        }

        private void SensitivitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (ros == null || !ros.IsConnected)
                return;

            int sensitivityValue = (int)e.NewValue;

            var msg = new Newtonsoft.Json.Linq.JObject
            {
                ["data"] = sensitivityValue
            };

            ros.Publish("/processing/sensitivity", msg);
            Console.WriteLine($"📤 Sensitivity Published: {sensitivityValue}");
        }

        private void OnSystemStatusReceived(JToken message)
        {
            bool emergencyActive = message["data"]?.ToObject<bool>() ?? false;

            Dispatcher.Invoke(() =>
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
