using DeDupe.Models.Analysis;
using DeDupe.Models.Media;
using DeDupe.Services;
using DeDupe.Services.Processing;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Globalization.DateTimeFormatting;
using Windows.System;
using Windows.UI.Core;

namespace DeDupe.Controls
{
    public sealed partial class ImageDetailCard : UserControl
    {
        private readonly ILogger<ImageDetailCard> _logger = App.Current.GetService<ILogger<ImageDetailCard>>();

        private static readonly IThumbnailService s_thumbnailService = App.Current.GetService<IThumbnailService>();

        private static readonly IDialogService s_dialogService = App.Current.GetService<IDialogService>();

        private const int ThumbnailDecodeWidth = 320;

        private const string Ellipsis = "…";

        private CancellationTokenSource? _loadCts;

        /// <summary>
        /// Off-tree TextBlock used to measure folder path candidates for start trimming.
        /// </summary>
        private TextBlock? _measureTextBlock;

        public ImageDetailCard()
        {
            InitializeComponent();
        }

        #region Loading

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            SelectionCheckBox.Checked += SelectionCheckBox_CheckedChanged;
            SelectionCheckBox.Unchecked += SelectionCheckBox_CheckedChanged;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            CancelPendingLoads();

            SelectionCheckBox.Checked -= SelectionCheckBox_CheckedChanged;
            SelectionCheckBox.Unchecked -= SelectionCheckBox_CheckedChanged;

            SelectableItem?.PropertyChanged -= OnSelectableItemPropertyChanged;
        }

        private void CancelPendingLoads()
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;
        }

        private async Task LoadThumbnailAsync(string imagePath, CancellationToken cancellationToken)
        {
            try
            {
                BitmapImage? bitmap = await s_thumbnailService.GetThumbnailAsync(imagePath, ThumbnailDecodeWidth, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();

                if (bitmap == null)
                {
                    // No decoder could read file - keep placeholder visible.
                    PlaceholderIcon.Visibility = Visibility.Visible;
                    return;
                }

                ImageThumbnail.Source = bitmap;
                PlaceholderIcon.Visibility = Visibility.Collapsed;
            }
            catch (OperationCanceledException)
            {
                // Card was recycled - discard silently
            }
        }

        #endregion Loading

        private void UpdateDisplay(SelectableItem item)
        {
            MediaMetadata metadata = item.Metadata;

            FileNameTextBlock.Text = metadata.FileName;
            FormatTextBlock.Text = metadata.ExtensionDisplay;
            FileSizeTextBlock.Text = metadata.FormattedFileSize;
            CreatedDateTextBlock.Text = FormatDate(metadata.CreatedDate);
            FilePathToolTipTextBlock.Text = metadata.FilePath;
            ToolTipService.SetToolTip(FolderPathTextBlock, metadata.DirectoryPath);
            UpdateFolderPathDisplay();

            UpdateResolutionDisplay(metadata);

            // Cancel any in-flight loads from previous item
            CancelPendingLoads();
            _loadCts = new CancellationTokenSource();
            CancellationToken ct = _loadCts.Token;

            // Clear old bitmap immediately to free memory
            ImageThumbnail.Source = null;
            PlaceholderIcon.Visibility = Visibility.Visible;

            _ = LoadThumbnailAsync(metadata.FilePath, ct);
            _ = EnsureDimensionsAndUpdateAsync(item, ct);
        }

        private void ClearDisplay()
        {
            CancelPendingLoads();

            FileNameTextBlock.Text = string.Empty;
            FolderPathTextBlock.Text = string.Empty;
            FilePathToolTipTextBlock.Text = string.Empty;
            ToolTipService.SetToolTip(FolderPathTextBlock, null);
            ResolutionTextBlock.Text = string.Empty;
            FileSizeTextBlock.Text = string.Empty;
            FormatTextBlock.Text = string.Empty;
            CreatedDateTextBlock.Text = string.Empty;
            ImageThumbnail.Source = null;
            PlaceholderIcon.Visibility = Visibility.Visible;
            SelectionCheckBox.IsChecked = false;
        }

        private void UpdateResolutionDisplay(MediaMetadata metadata)
        {
            if (metadata.Width > 0 && metadata.Height > 0)
            {
                ResolutionTextBlock.Text = metadata.Resolution;
            }
            else
            {
                ResolutionTextBlock.Text = "...";
            }
        }

        private async Task EnsureDimensionsAndUpdateAsync(SelectableItem item, CancellationToken cancellationToken)
        {
            try
            {
                SourceMedia source = item.Item.Source;

                if (!source.AreDimensionsLoaded)
                {
                    await source.EnsureDimensionsLoadedAsync();
                }

                cancellationToken.ThrowIfCancellationRequested();

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (SelectableItem == item)
                    {
                        ResolutionTextBlock.Text = source.Metadata.Resolution;
                    }
                });
            }
            catch (OperationCanceledException)
            {
                // Card was recycled - discard silently
            }
            catch (Exception ex)
            {
                LogDimensionLoadFailed(item.FilePath, ex);

                if (cancellationToken.IsCancellationRequested)
                    return;

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (SelectableItem == item && ResolutionTextBlock.Text == "...")
                    {
                        ResolutionTextBlock.Text = "\u2014";
                    }
                });
            }
        }

        private static string FormatDate(DateTime date)
        {
            if (date == default || date == DateTime.MinValue)
            {
                return "";
            }

            // Globalized formatting
            DateTimeFormatter formatter = new("shortdate");
            return formatter.Format(date);
        }

        /// <summary>
        /// Raised when the user double-taps the image to open it in a viewer.
        /// </summary>
        public event EventHandler<SelectableItem>? ImageOpenRequested;

        private void OpenItem_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (SelectableItem == null)
            {
                return;
            }

            ImageOpenRequested?.Invoke(this, SelectableItem);
        }

        #region Folder Path

        private void FolderPathTextBlock_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5)
            {
                UpdateFolderPathDisplay();
            }
        }

        /// <summary>
        /// Shows the containing folder, trimmed at the start so the folders nearest to the file stay visible.
        /// </summary>
        private void UpdateFolderPathDisplay()
        {
            string directoryPath = SelectableItem?.Metadata.DirectoryPath ?? string.Empty;
            double availableWidth = FolderPathTextBlock.ActualWidth;

            // Before the first layout pass the width is unknown; SizeChanged trims once it is.
            FolderPathTextBlock.Text = availableWidth > 0 ? TrimPathStart(directoryPath, availableWidth) : directoryPath;
        }

        /// <summary>
        /// Drops leading path segments and prefixes an ellipsis until the path fits into <paramref name="maxWidth"/>.
        /// The last segment is always kept; if it is still too wide, TextTrimming cuts it at the end.
        /// </summary>
        private string TrimPathStart(string path, double maxWidth)
        {
            // 1px tolerance for layout rounding, so TextTrimming never adds a second ellipsis.
            double fitWidth = maxWidth - 1;

            if (string.IsNullOrEmpty(path) || MeasureTextWidth(path) <= fitWidth)
            {
                return path;
            }

            char separator = Path.DirectorySeparatorChar;
            string[] segments = path.Split(separator, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length <= 1)
            {
                return path;
            }

            string candidate = path;
            for (int start = 1; start < segments.Length; start++)
            {
                candidate = Ellipsis + separator + string.Join(separator, segments, start, segments.Length - start);
                if (MeasureTextWidth(candidate) <= fitWidth)
                {
                    return candidate;
                }
            }

            return candidate;
        }

        private double MeasureTextWidth(string text)
        {
            _measureTextBlock ??= new TextBlock
            {
                FontSize = FolderPathTextBlock.FontSize,
                FontFamily = FolderPathTextBlock.FontFamily,
                FontWeight = FolderPathTextBlock.FontWeight,
                TextWrapping = TextWrapping.NoWrap
            };

            _measureTextBlock.Text = text;
            _measureTextBlock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return _measureTextBlock.DesiredSize.Width;
        }

        #endregion Folder Path

        #region File Explorer

        private async void ShowInExplorer_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            e.Handled = true;
            await ShowInExplorerAsync();
        }

        private async void ShowInExplorer_Click(object sender, RoutedEventArgs e)
        {
            await ShowInExplorerAsync();
        }

        /// <summary>
        /// Opens File Explorer with the file selected. Falls back to the containing folder if the file no longer exists.
        /// </summary>
        private async Task ShowInExplorerAsync()
        {
            if (SelectableItem == null)
            {
                return;
            }

            MediaMetadata metadata = SelectableItem.Metadata;

            try
            {
                if (await s_dialogService.OpenFileInExplorerAsync(metadata.FilePath))
                {
                    return;
                }

                if (Directory.Exists(metadata.DirectoryPath))
                {
                    await s_dialogService.OpenFolderInExplorerAsync(metadata.DirectoryPath, createIfMissing: false);
                }
            }
            catch (Exception ex)
            {
                LogShowInExplorerFailed(metadata.FilePath, ex);
            }
        }

        private void CopyPath_Click(object sender, RoutedEventArgs e)
        {
            if (SelectableItem == null)
            {
                return;
            }

            string filePath = SelectableItem.FilePath;

            try
            {
                DataPackage dataPackage = new()
                {
                    RequestedOperation = DataPackageOperation.Copy
                };
                dataPackage.SetText(filePath);
                Clipboard.SetContent(dataPackage);
            }
            catch (Exception ex)
            {
                LogCopyPathFailed(filePath, ex);
            }
        }

        #endregion File Explorer

        #region Selection

        public static readonly DependencyProperty SelectableItemProperty = DependencyProperty.Register(nameof(SelectableItem), typeof(SelectableItem), typeof(ImageDetailCard), new PropertyMetadata(null, OnSelectableItemChanged));

        public SelectableItem? SelectableItem
        {
            get => (SelectableItem?)GetValue(SelectableItemProperty);
            set => SetValue(SelectableItemProperty, value);
        }

        private static void OnSelectableItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImageDetailCard control)
                return;

            if (e.OldValue is SelectableItem oldItem)
            {
                oldItem.PropertyChanged -= control.OnSelectableItemPropertyChanged;
            }

            if (e.NewValue is SelectableItem newItem)
            {
                newItem.PropertyChanged += control.OnSelectableItemPropertyChanged;
                control.UpdateDisplay(newItem);
                control.UpdateSelection(newItem.IsSelected);
            }
            else
            {
                control.ClearDisplay();
            }
        }

        private void OnSelectableItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (sender is SelectableItem item && e.PropertyName == nameof(SelectableItem.IsSelected))
            {
                UpdateSelection(item.IsSelected);
            }
        }

        private void UpdateSelection(bool isSelected)
        {
            if (SelectionCheckBox.IsChecked != isSelected)
            {
                SelectionCheckBox.IsChecked = isSelected;
            }

            VisualStateManager.GoToState(this, isSelected ? "Selected" : "Unselected", true);
        }

        private void SelectionCheckBox_CheckedChanged(object sender, RoutedEventArgs e)
        {
            if (SelectableItem != null && SelectionCheckBox.IsChecked.HasValue)
            {
                SelectableItem.IsSelected = SelectionCheckBox.IsChecked.Value;
            }
        }

        private void OnCardPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (SelectableItem == null)
            {
                return;
            }

            // Right button opens the context menu; only other presses toggle selection.
            if (e.GetCurrentPoint(CardBorder).Properties.IsRightButtonPressed)
            {
                return;
            }

            CoreVirtualKeyStates ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
            bool isCtrlPressed = (ctrlState & CoreVirtualKeyStates.Down) != 0;

            if (isCtrlPressed)
            {
                SelectableItem.IsSelected = !SelectableItem.IsSelected;
                e.Handled = true;
            }
        }

        #endregion Selection

        #region Logging

        [LoggerMessage(Level = LogLevel.Warning, Message = "Dimension load skipped for {FilePath}")]
        private partial void LogDimensionLoadFailed(string filePath, Exception ex);

        [LoggerMessage(Level = LogLevel.Warning, Message = "File launch failed for {FilePath}")]
        private partial void LogFileLaunchFailed(string filePath, Exception ex);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Show in File Explorer failed for {FilePath}")]
        private partial void LogShowInExplorerFailed(string filePath, Exception ex);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Copy path to clipboard failed for {FilePath}")]
        private partial void LogCopyPathFailed(string filePath, Exception ex);

        #endregion Logging
    }
}
