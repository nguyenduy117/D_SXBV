using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace StructuralLayoutEngine
{
    /// <summary>
    /// Thanh tiến trình nổi chuẩn phong cách DNT_Slab / DNT_Foundation:
    /// - Bước hiển thị tỷ lệ: 0.1% (0.0% -> 100.0%)
    /// - Đồng hồ thời gian thực: bước 0.1s
    /// - Tự động điều tiết khung hình (Throttle) giúp máy yếu chạy cực nhẹ mà vẫn mượt
    /// </summary>
    public class DntProgressWindow : Window, IDisposable
    {
        private readonly TextBlock _txtTitle;
        private readonly TextBlock _txtPercent;
        private readonly TextBlock _txtDetail;
        private readonly Border _barTrack;
        private readonly Border _barFill;

        private readonly Stopwatch _stopwatch;
        private double _currentPercent = 0.0;
        private long _lastRenderMs = -200;
        private double _lastRenderedPct = -1.0;
        private double _trackWidth = 404.0;
        private bool _isDisposed = false;

        public DntProgressWindow(string title = "⚡ ĐANG PHÂN TÍCH & SẮP XẾP BẢN VẼ")
        {
            // Cấu hình cửa sổ nổi không viền trong suốt để tạo hiệu ứng đổ bóng Card
            Width = 460;
            Height = 148;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Segoe UI");

            // Khung Card trắng bo góc đổ bóng giống hệt DNT_Slab
            Border card = new Border
            {
                Margin = new Thickness(14),
                CornerRadius = new CornerRadius(10),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(20, 16, 20, 16),
                Effect = new DropShadowEffect
                {
                    Color = Color.FromRgb(15, 23, 42),
                    BlurRadius = 18,
                    ShadowDepth = 4,
                    Opacity = 0.22
                }
            };

            Grid rootGrid = new Grid();
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // HÀNG 1: TIÊU ĐỀ BÊN TRÁI + TỶ LỆ % (0.1%) BÊN PHẢI
            Grid headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _txtTitle = new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_txtTitle, 0);

            _txtPercent = new TextBlock
            {
                Text = "0.0%",
                FontSize = 15.5,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(13, 148, 136)), // Xanh Teal đậm chuẩn DNT_Slab
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_txtPercent, 1);

            headerGrid.Children.Add(_txtTitle);
            headerGrid.Children.Add(_txtPercent);
            Grid.SetRow(headerGrid, 0);

            // HÀNG 2: THANH PILL PROGRESS BAR CHUYỂN MÀU XANH NGỌC
            _barTrack = new Border
            {
                Height = 11,
                CornerRadius = new CornerRadius(5.5),
                Background = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                Margin = new Thickness(0, 2, 0, 10),
                ClipToBounds = true
            };

            LinearGradientBrush gradBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5)
            };
            gradBrush.GradientStops.Add(new GradientStop(Color.FromRgb(14, 165, 233), 0.0));  // Cyan Blue
            gradBrush.GradientStops.Add(new GradientStop(Color.FromRgb(16, 185, 129), 1.0));  // Emerald Green

            _barFill = new Border
            {
                Height = 11,
                Width = 0,
                CornerRadius = new CornerRadius(5.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = gradBrush
            };
            _barTrack.Child = _barFill;
            _barTrack.SizeChanged += (s, e) =>
            {
                if (e.NewSize.Width > 0)
                {
                    _trackWidth = e.NewSize.Width;
                    _barFill.Width = (_currentPercent / 100.0) * _trackWidth;
                }
            };
            Grid.SetRow(_barTrack, 1);

            // HÀNG 3: ĐỒNG HỒ THỰC 0.1s + TRẠNG THÁI CHI TIẾT
            _txtDetail = new TextBlock
            {
                Text = "⏱ 0.0s  |  Đang khởi tạo bộ nhớ dàn trang...",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetRow(_txtDetail, 2);

            rootGrid.Children.Add(headerGrid);
            rootGrid.Children.Add(_barTrack);
            rootGrid.Children.Add(_txtDetail);

            card.Child = rootGrid;
            Content = card;

            _stopwatch = Stopwatch.StartNew();
        }

        /// <summary>
        /// Hiển thị ngay thanh tiến trình trên màn hình AutoCAD
        /// </summary>
        public static DntProgressWindow ShowOverlay(string title = "⚡ ĐANG PHÂN TÍCH & SẮP XẾP BẢN VẼ")
        {
            var win = new DntProgressWindow(title);
            try
            {
                var helper = new System.Windows.Interop.WindowInteropHelper(win);
                helper.Owner = Autodesk.AutoCAD.ApplicationServices.Application.MainWindow.Handle;
            }
            catch { }

            win.Show();
            win.PumpUi();
            return win;
        }

        /// <summary>
        /// Cập nhật tiến trình mượt theo từng bước nhỏ 0.1% và thời gian thực 0.1s
        /// </summary>
        public void Report(double targetPercent, string statusMessage, bool smoothMicroSteps = true)
        {
            if (_isDisposed) return;

            targetPercent = Math.Max(0.0, Math.Min(100.0, targetPercent));

            // Nội suy nhảy êm từng bước nhỏ (0.1%..0.8%) nếu khoảng cách giữa 2 mốc lớn, đồng thời tiết kiệm CPU
            if (smoothMicroSteps && targetPercent > _currentPercent + 0.2)
            {
                double diff = targetPercent - _currentPercent;
                // Chia tối đa 8 nhịp micro trên mỗi bước để mắt nhìn thấy số nhảy lẻ 0.1% cực êm mà không trễ máy
                double step = Math.Max(0.1, Math.Round(diff / 8.0, 1));
                while (_currentPercent + step < targetPercent)
                {
                    _currentPercent = Math.Round(_currentPercent + step, 1);
                    RenderIfDue(statusMessage, force: false);
                }
            }

            _currentPercent = Math.Round(targetPercent, 1);
            RenderIfDue(statusMessage, force: targetPercent >= 99.9 || (_stopwatch.ElapsedMilliseconds - _lastRenderMs >= 95));
        }

        /// <summary>
        /// Gọi trong các vòng lặp nhỏ để đồng hồ 0.1s vẫn nhảy đều ngay cả khi đang xử lý 1 cụm nặng
        /// </summary>
        public void TickClockOnly(string statusMessage = null)
        {
            if (_isDisposed) return;
            if (_stopwatch.ElapsedMilliseconds - _lastRenderMs >= 100)
            {
                RenderIfDue(statusMessage, force: true);
            }
        }

        /// <summary>
        /// Chốt 100.0% và dừng một nhịp ngắn 0.18s cho người dùng kịp nhìn thấy trạng thái Hoàn tất
        /// </summary>
        public void Complete(string doneMessage = "Hoàn tất sắp xếp & dàn trang bản vẽ!")
        {
            if (_isDisposed) return;
            _currentPercent = 100.0;
            _txtPercent.Text = "100%";
            _barFill.Width = _trackWidth;
            double sec = Math.Round(_stopwatch.Elapsed.TotalSeconds, 1);
            _txtDetail.Text = $"⏱ {sec:0.0}s  |  {doneMessage}";
            PumpUi();
            System.Threading.Thread.Sleep(180);
        }

        private void RenderIfDue(string statusMessage, bool force)
        {
            long nowMs = _stopwatch.ElapsedMilliseconds;
            bool pctChanged = Math.Abs(_currentPercent - _lastRenderedPct) >= 0.1;
            bool timeTick100ms = (nowMs - _lastRenderMs) >= 100; // Bước 0.1s thực tế

            // Tránh ép WPF vẽ lại quá 35 lần/giây (~28ms) trên máy yếu trừ phi force = true
            if (!force && !timeTick100ms && (!pctChanged || (nowMs - _lastRenderMs) < 25))
                return;

            _lastRenderMs = nowMs;
            _lastRenderedPct = _currentPercent;

            double elapsedSec = Math.Floor(nowMs / 100.0) / 10.0; // Làm tròn chuẩn bước 0.1s
            _txtPercent.Text = (_currentPercent >= 100.0) ? "100%" : $"{_currentPercent:0.0}%";
            _barFill.Width = Math.Max(0.0, Math.Min(_trackWidth, (_currentPercent / 100.0) * _trackWidth));

            if (!string.IsNullOrEmpty(statusMessage))
            {
                _txtDetail.Text = $"⏱ {elapsedSec:0.0}s  |  {statusMessage}";
            }

            PumpUi();
        }

        private void PumpUi()
        {
            try
            {
                Dispatcher.Invoke(DispatcherPriority.Background, new Action(delegate { }));
            }
            catch { }
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            try
            {
                _stopwatch.Stop();
                Close();
            }
            catch { }
        }
    }
}