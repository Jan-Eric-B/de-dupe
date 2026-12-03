using DeDupe.Models.Analysis;
using DeDupe.Services.Processing;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.System;
using Windows.UI.Core;

namespace DeDupe.Controls
{
    public sealed partial class ImageGroupCard : UserControl
    {
        /// <summary>
        /// Decoding is throttled and logged by the service, shared across all cards.
        /// </summary>
        private static readonly IThumbnailService s_thumbnailService = App.Current.GetService<IThumbnailService>();

        private CancellationTokenSource? _loadCts;

        public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(nameof(Group), typeof(SimilarityGroup), typeof(ImageGroupCard), new PropertyMetadata(null, OnGroupChanged));

        public SimilarityGroup? Group
        {
            get => (SimilarityGroup?)GetValue(GroupProperty);
            set => SetValue(GroupProperty, value);
        }

        public ImageGroupCard()
        {
            InitializeComponent();
            Unloaded += OnUnloaded;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            CancelPendingLoads();
        }

        private void CancelPendingLoads()
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;
        }

        private static void OnGroupChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ImageGroupCard control)
            {
                control.CancelPendingLoads();
                control.UpdateStackedImages();
            }
        }

        private void OnCardPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            CoreVirtualKeyStates ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
            bool isCtrlPressed = (ctrlState & CoreVirtualKeyStates.Down) != 0;

            if (isCtrlPressed && Group != null)
            {
                Group.ToggleSelection();
                e.Handled = true; // Prevent other click behaviors
            }
        }

        private void UpdateStackedImages()
        {
            StackedThumbnails.Children.Clear();

            if (Group == null || Group.Count == 0)
            {
                PlaceholderIcon.Visibility = Visibility.Visible;
                return;
            }

            PlaceholderIcon.Visibility = Visibility.Collapsed;

            _loadCts = new CancellationTokenSource();
            CancellationToken ct = _loadCts.Token;

            // 4 images for display
            List<string> imagesToShow = [.. Group.GetImageThumbnailPaths().Take(4)];
            int imageCount = imagesToShow.Count;

            // Calculate stacking offsets
            for (int i = imageCount - 1; i >= 0; i--)
            {
                CreateStackedImage(imagesToShow[i], i, imageCount, ct);
            }
        }

        private void CreateStackedImage(string imagePath, int index, int totalCount, CancellationToken cancellationToken)
        {
            Border imageBorder = new()
            {
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Shadow = new ThemeShadow()
            };

            // Offset based on position in stack
            double offsetX = (totalCount - 1 - index) * 16;
            double offsetY = (totalCount - 1 - index) * 12;
            imageBorder.Margin = new Thickness(offsetX, offsetY, -offsetX, -offsetY);

            Image image = new()
            {
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            _ = LoadImageAsync(image, imagePath, 180, cancellationToken);

            imageBorder.Child = image;
            // Add to grid (back to front)
            StackedThumbnails.Children.Add(imageBorder);
        }

        private static async Task LoadImageAsync(Image imageControl, string imagePath, int decodeWidth, CancellationToken cancellationToken)
        {
            try
            {
                BitmapImage? bitmap = await s_thumbnailService.GetThumbnailAsync(imagePath, decodeWidth, cancellationToken);

                if (bitmap != null)
                {
                    imageControl.Source = bitmap;
                }
            }
            catch (OperationCanceledException)
            {
                // Card was recycled or unloaded - silently discard
            }
        }
    }
}