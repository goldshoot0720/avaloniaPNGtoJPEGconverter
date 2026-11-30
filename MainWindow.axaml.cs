using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using ImageMagick;
using SkiaSharp;

namespace PngToJpegConverter;

public partial class MainWindow : Window
{
    private static readonly FilePickerFileType ImageFileType = new("圖片檔案")
    {
        Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.avif", "*.bmp", "*.gif", "*.tif", "*.tiff", "*.heic", "*.heif" },
        AppleUniformTypeIdentifiers = new[] { "public.image" },
        MimeTypes = new[] { "image/*" }
    };

    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private readonly ObservableCollection<SourceImage> _sources = new();
    private readonly List<string> _temporaryFiles = new();
    private string? _inputFolderPath;
    private string? _outputFolderPath;
    private bool _isBusy;
    private static readonly IBrush ReadyColor = Brush.Parse("#49765D");
    private static readonly IBrush WorkingColor = Brush.Parse("#6848C6");
    private static readonly IBrush ErrorColor = Brush.Parse("#A53D46");

    public MainWindow()
    {
        InitializeComponent();
        SelectedFilesList.ItemsSource = _sources;
        QualitySlider.PropertyChanged += QualitySlider_PropertyChanged;
        DropZone.AddHandler(DragDrop.DragOverEvent, DropZone_DragOver);
        DropZone.AddHandler(DragDrop.DragLeaveEvent, (_, _) => SetDropHighlight(false));
        DropZone.AddHandler(DragDrop.DropEvent, DropZone_Drop);
        UpdateQualityText();
        RefreshSelectionState();
        LoadPreview();
    }

    private void WorkspaceScroll_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 800;
        Classes.Set("compact", compact);
        Classes.Set("small", e.NewSize.Width < 520);
        Workspace.Height = compact ? double.NaN : Math.Max(560, e.NewSize.Height - Workspace.Margin.Top - Workspace.Margin.Bottom);
    }

    private void DropZone_DragOver(object? sender, DragEventArgs e)
    {
        bool canDrop = !_isBusy && e.DataTransfer.Formats.Contains(DataFormat.File);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        SetDropHighlight(canDrop);
        e.Handled = true;
    }

    private void SetDropHighlight(bool active)
    {
        DropZone.Classes.Set("dragging", active);
        DropTitle.Text = active ? "放開以匯入圖片" : "拖曳圖片至此";
    }

    private async void DropZone_Drop(object? sender, DragEventArgs e)
    {
        SetDropHighlight(false);
        e.Handled = true;
        if (!_isBusy && e.DataTransfer.TryGetFiles() is { } items)
        {
            await AddLocalSourcesAsync(items.Select(item => item.TryGetLocalPath()).OfType<string>().ToArray());
        }
    }

    private async void ChooseFilesButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "選擇圖片檔案",
            AllowMultiple = true,
            FileTypeFilter = new[] { ImageFileType }
        });

        await AddLocalSourcesAsync(files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray());
    }

    private async void ChooseInputFolderButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "選擇輸入資料夾",
            AllowMultiple = false
        });

        var folder = folders.FirstOrDefault();
        if (folder?.Path.LocalPath is not { Length: > 0 } folderPath)
        {
            return;
        }

        await AddLocalSourcesAsync(new[] { folderPath });
    }

    private async void ChooseOutputFolderButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "選擇輸出資料夾",
            AllowMultiple = false
        });

        var folder = folders.FirstOrDefault();
        if (folder?.Path.LocalPath is not { Length: > 0 } folderPath)
        {
            return;
        }

        _outputFolderPath = folderPath;
        OutputFolderText.Text = folderPath;
        DefaultOutputHint.IsVisible = false;
        SetStatus("已更新輸出資料夾");
    }

    private async void AddUrlButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await AddUrlSourceAsync();
    }

    private async void ImageUrlTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await AddUrlSourceAsync();
        }
    }

    private async void ConvertButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isBusy || _sources.Count == 0)
        {
            return;
        }

        await ConvertAllAsync();
    }

    private void ClearButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ClearSelection();
    }

    private void QualitySlider_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Slider.ValueProperty)
        {
            UpdateQualityText();
        }
    }

    private async Task AddLocalSourcesAsync(string[] paths)
    {
        if (_isBusy || paths.Length == 0)
        {
            return;
        }

        var existing = new HashSet<string>(_sources.Select(source => source.Identity), StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = IncludeSubfoldersCheckBox.IsChecked == true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        SetBusy(true);
        SetStatus("正在讀取圖片…", WorkingColor);

        try
        {
            var images = await Task.Run(() =>
            {
                var images = new List<SourceImage>();
                foreach (var path in paths)
                {
                    IEnumerable<string> files = Directory.Exists(path)
                        ? Directory.EnumerateFiles(path, "*", options)
                        : new[] { path };
                    foreach (var file in files.Where(existing.Add))
                    {
                        try
                        {
                            images.Add(SourceImage.FromLocalFile(file, GetImageInfo(file)));
                        }
                        catch (InvalidOperationException)
                        {
                            // Folders may contain files that are not images.
                        }
                    }
                }
                return images;
            });

            foreach (var image in images)
            {
                _sources.Add(image);
            }
            _inputFolderPath = paths.LastOrDefault(Directory.Exists) ?? _inputFolderPath;
            if (images.Count > 0)
            {
                SetStatus($"已加入 {images.Count:N0} 張圖片");
            }
            else
            {
                ShowError("沒有可新增的圖片，請檢查檔案格式或是否已在清單中。");
            }
            RefreshSelectionState();
        }
        catch (Exception ex)
        {
            ShowError($"無法匯入圖片：{ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task AddUrlSourceAsync()
    {
        if (_isBusy)
        {
            return;
        }
        var url = ImageUrlTextBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            ShowError("請先輸入圖片網址或本機圖片路徑。");
            return;
        }

        if (File.Exists(url))
        {
            var count = _sources.Count;
            await AddLocalSourcesAsync(new[] { Path.GetFullPath(url) });
            if (_sources.Count > count)
            {
                ImageUrlTextBox.Text = "";
            }
            return;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            ShowError("請輸入有效的 http/https 圖片網址，或貼上已下載圖片的本機完整路徑。");
            return;
        }

        if (_sources.Any(source => source.Identity.Equals(uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase)))
        {
            ShowError("這個網址已在清單中。");
            return;
        }

        SetBusy(true);
        SetStatus("正在下載圖片…", WorkingColor);

        try
        {
            var downloadedImage = await DownloadImageAsync(uri);
            var imageInfo = GetImageInfo(downloadedImage.TempPath);
            var displayName = GetDisplayNameFromUrl(downloadedImage.SourceUri, _sources.Count + 1);

            _temporaryFiles.Add(downloadedImage.TempPath);
            _sources.Add(SourceImage.FromUrl(downloadedImage.TempPath, uri.AbsoluteUri, displayName, imageInfo));

            ImageUrlTextBox.Text = "";
            SetStatus($"已加入網址圖片：{displayName}");
            RefreshSelectionState();
        }
        catch (Exception ex)
        {
            ShowError($"無法加入網址圖片：{ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static async Task<DownloadedImage> DownloadImageAsync(Uri uri)
    {
        var errors = new List<string>();

        foreach (var candidate in GetImageUriCandidates(uri))
        {
            try
            {
                var tempPath = await DownloadImageCandidateAsync(candidate);
                return new DownloadedImage(tempPath, candidate);
            }
            catch (Exception ex)
            {
                errors.Add($"{candidate}：{ex.Message}");
            }
        }

        throw new InvalidOperationException(errors.Count == 0
            ? "無法下載圖片。"
            : string.Join(Environment.NewLine, errors));
    }

    private static async Task<string> DownloadImageCandidateAsync(Uri uri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        request.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/jpeg,image/png,image/bmp,image/gif,image/*,*/*;q=0.8");
        request.Headers.TryAddWithoutValidation("Referer", GetRefererForImageHost(uri));

        using var response = await HttpClient.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"網址沒有直接回傳圖片，Content-Type 是 {mediaType}。請複製圖片的直接連結，或先下載後用「選擇圖片」加入。");
        }

        var tempDirectory = Path.Combine(Path.GetTempPath(), "PngToJpegConverter");
        Directory.CreateDirectory(tempDirectory);

        var extension = GetExtensionFromMediaType(mediaType) ?? Path.GetExtension(uri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(extension) || extension.Length > 6)
        {
            extension = ".img";
        }

        var tempPath = Path.Combine(tempDirectory, $"{Guid.NewGuid():N}{extension}");
        await using (var source = await response.Content.ReadAsStreamAsync())
        await using (var target = File.Create(tempPath))
        {
            await source.CopyToAsync(target);
        }

        try
        {
            _ = GetImageInfo(tempPath);
        }
        catch
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // If cleanup fails, the file is in the temp folder and can be overwritten later.
            }

            throw new InvalidOperationException("下載完成，但內容無法解碼成圖片。這通常表示網址回傳的是 HTML 頁面、不是直接圖片連結，或格式需要手動安裝 ImageMagick 才能支援。");
        }

        return tempPath;
    }

    private static IEnumerable<Uri> GetImageUriCandidates(Uri uri)
    {
        foreach (var cleanedUri in GetCleanImageUris(uri))
        {
            if (!cleanedUri.AbsoluteUri.Equals(uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
            {
                yield return cleanedUri;
            }
        }

        yield return uri;
    }

    private static IEnumerable<Uri> GetCleanImageUris(Uri uri)
    {
        var absolutePath = uri.GetLeftPart(UriPartial.Path);
        var extensions = new[] { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif" };

        foreach (var extension in extensions)
        {
            var index = absolutePath.IndexOf(extension, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                continue;
            }

            var endIndex = index + extension.Length;
            if (endIndex < absolutePath.Length && absolutePath[endIndex] == '@')
            {
                yield return new Uri(absolutePath[..endIndex]);
            }
        }
    }

    private static string GetRefererForImageHost(Uri uri)
    {
        return uri.Host.EndsWith("hdslb.com", StringComparison.OrdinalIgnoreCase)
            ? "https://www.bilibili.com/"
            : $"{uri.Scheme}://{uri.Host}/";
    }

    private async Task ConvertAllAsync()
    {
        SetBusy(true);
        ConversionProgress.Maximum = _sources.Count;
        ConversionProgress.Value = 0;
        ConversionProgress.IsVisible = true;
        ConvertLabel.Text = "轉換中…";

        var quality = (int)Math.Round(QualitySlider.Value);
        var usedOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var completed = 0;
        var failed = 0;

        try
        {
            foreach (var source in _sources)
            {
                SetStatus($"正在轉換 {completed + failed + 1:N0} / {_sources.Count:N0}", WorkingColor);

                try
                {
                    var outputPath = GetOutputPath(source, usedOutputs);
                    await Task.Run(() => ConvertImageToJpeg(source.FilePath, outputPath, quality));
                    completed++;
                }
                catch
                {
                    failed++;
                }
                ConversionProgress.Value = completed + failed;
            }

            if (failed == 0)
            {
                SetStatus($"轉換完成，已輸出 {completed:N0} 張 JPEG");
            }
            else
            {
                ShowError($"轉換結束，成功 {completed:N0} 張，失敗 {failed:N0} 張");
            }
        }
        finally
        {
            ConversionProgress.IsVisible = false;
            SetBusy(false);
        }
    }

    private void SelectedFilesList_SelectionChanged(object? sender, SelectionChangedEventArgs e) => LoadPreview();

    private void LoadPreview()
    {
        var previous = PreviewImage.Source as Bitmap;
        PreviewImage.Source = null;
        previous?.Dispose();
        var selected = SelectedFilesList.SelectedItem as SourceImage;
        EmptyPreview.IsVisible = true;
        ImageInfoText.IsVisible = selected is not null;
        if (selected is null)
        {
            PreviewHint.Text = "等待選取圖片";
            ImageInfoText.Text = "";
            return;
        }

        ImageInfoText.Text = $"{selected.DisplayName}  ·  {selected.Size.Width:N0} × {selected.Size.Height:N0} px";
        try
        {
            PreviewImage.Source = CreatePreviewBitmap(selected);
            EmptyPreview.IsVisible = false;
        }
        catch (Exception ex)
        {
            PreviewHint.Text = "無法顯示預覽";
            ShowError($"無法預覽 {selected.DisplayName}：{ex.Message}");
        }
    }

    private static ImageSize GetImageInfo(string path)
    {
        try
        {
            using var codec = SKCodec.Create(path);
            if (codec is not null)
            {
                return new ImageSize(codec.Info.Width, codec.Info.Height);
            }
        }
        catch
        {
            // Fall through to Magick.NET for formats Skia cannot decode, such as AVIF.
        }

        try
        {
            using var image = new MagickImage(path);
            return new ImageSize((int)image.Width, (int)image.Height);
        }
        catch
        {
            throw new InvalidOperationException("這不是有效的圖片，或是不支援的圖片格式。若需要更完整格式支援，請手動安裝 ImageMagick 後再試。");
        }
    }

    private static void ConvertImageToJpeg(string sourcePath, string outputPath, int quality)
    {
        try
        {
            using var input = File.OpenRead(sourcePath);
            using var bitmap = SKBitmap.Decode(input);
            if (bitmap is null)
            {
                throw new InvalidOperationException("無法使用 SkiaSharp 讀取圖片。");
            }

            using var surface = SKSurface.Create(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(bitmap, 0, 0);
            canvas.Flush();

            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 1, 100));
            if (data is null)
            {
                throw new InvalidOperationException("無法建立 JPEG 圖片。");
            }

            EnsureOutputDirectory(outputPath);
            using var output = File.Open(outputPath, FileMode.Create, FileAccess.Write);
            data.SaveTo(output);
            return;
        }
        catch
        {
            ConvertImageToJpegWithMagick(sourcePath, outputPath, quality);
        }
    }

    private static void ConvertImageToJpegWithMagick(string sourcePath, string outputPath, int quality)
    {
        try
        {
            using var image = new MagickImage(sourcePath);
            image.AutoOrient();
            image.BackgroundColor = MagickColors.White;
            image.Alpha(AlphaOption.Remove);
            image.Format = MagickFormat.Jpeg;
            image.Quality = (uint)Math.Clamp(quality, 1, 100);

            EnsureOutputDirectory(outputPath);
            image.Write(outputPath);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"無法轉換此圖片格式。請手動安裝 ImageMagick 後再試。詳細資訊：{ex.Message}");
        }
    }

    private static void EnsureOutputDirectory(string outputPath)
    {
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private string GetOutputPath(SourceImage source, ISet<string> usedOutputs)
    {
        var directory = _outputFolderPath ??
            (source.IsUrlSource ? AppContext.BaseDirectory : Path.GetDirectoryName(source.FilePath)) ??
            AppContext.BaseDirectory;

        var fileName = SanitizeFileName(Path.GetFileNameWithoutExtension(source.DisplayName));
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = "converted-image";
        }

        var candidate = Path.Combine(directory, $"{fileName}.jpg");

        if (!File.Exists(candidate) && usedOutputs.Add(candidate))
        {
            return candidate;
        }

        var index = 1;
        while (true)
        {
            var numbered = Path.Combine(directory, $"{fileName}-{index}.jpg");
            if (!File.Exists(numbered) && usedOutputs.Add(numbered))
            {
                return numbered;
            }

            index++;
        }
    }

    private void RefreshSelectionState()
    {
        SourceSummaryText.Text = $"{_sources.Count:N0}";
        EmptyQueue.IsVisible = _sources.Count == 0;
        InputFolderText.IsVisible = _inputFolderPath is not null;
        InputFolderText.Text = _inputFolderPath is null ? "" : $"輸入資料夾：{_inputFolderPath}";
        if (_sources.Count > 0 && SelectedFilesList.SelectedIndex < 0)
        {
            SelectedFilesList.SelectedIndex = 0;
        }
        UpdateActions();
    }

    private void ClearSelection()
    {
        SelectedFilesList.SelectedIndex = -1;
        _sources.Clear();
        _inputFolderPath = null;
        SetStatus("準備就緒");
        ImageUrlTextBox.Text = "";
        RefreshSelectionState();
        DeleteTemporaryFiles();
    }

    private void SetBusy(bool isBusy)
    {
        _isBusy = isBusy;
        ChooseFilesButton.IsEnabled = !isBusy;
        ChooseInputFolderButton.IsEnabled = !isBusy;
        ChooseOutputFolderButton.IsEnabled = !isBusy;
        AddUrlButton.IsEnabled = !isBusy;
        ImageUrlTextBox.IsEnabled = !isBusy;
        IncludeSubfoldersCheckBox.IsEnabled = !isBusy;
        QualitySlider.IsEnabled = !isBusy;
        UpdateActions();
    }

    private void UpdateActions()
    {
        ConvertButton.IsEnabled = !_isBusy && _sources.Count > 0;
        ClearButton.IsEnabled = !_isBusy && (_sources.Count > 0 || _inputFolderPath is not null);
        if (!ConversionProgress.IsVisible)
        {
            ConvertLabel.Text = _sources.Count == 0 ? "轉換成 JPEG" : $"轉換 {_sources.Count:N0} 張圖片為 JPEG";
        }
    }

    private void SetStatus(string message, IBrush? color = null)
    {
        StatusDot.Fill = color ?? ReadyColor;
        StatusText.Text = message;
    }

    private void ShowError(string message) => SetStatus(message, ErrorColor);

    private void UpdateQualityText()
    {
        QualityText.Text = $"{(int)Math.Round(QualitySlider.Value)}%";
    }

    private void DeleteTemporaryFiles()
    {
        foreach (var path in _temporaryFiles)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best effort cleanup for downloaded preview files.
            }
        }

        _temporaryFiles.Clear();
    }

    private static string GetDisplayNameFromUrl(Uri uri, int index)
    {
        var fileName = Path.GetFileName(uri.LocalPath);
        var modifierIndex = fileName.IndexOf('@');
        if (modifierIndex > 0)
        {
            fileName = fileName[..modifierIndex];
        }

        return string.IsNullOrWhiteSpace(fileName)
            ? $"url-image-{index}.png"
            : fileName;
    }

    private static string? GetExtensionFromMediaType(string? mediaType)
    {
        return mediaType?.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/jpg" => ".jpg",
            "image/avif" => ".avif",
            "image/heic" => ".heic",
            "image/heif" => ".heif",
            "image/tiff" => ".tif",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "image/bmp" => ".bmp",
            _ => null
        };
    }

    private static string SanitizeFileName(string fileName)
    {
        foreach (var character in Path.GetInvalidFileNameChars())
        {
            fileName = fileName.Replace(character, '_');
        }

        return fileName.Trim();
    }

    private static Bitmap CreatePreviewBitmap(SourceImage source)
    {
        const int maxSide = 1000;
        try
        {
            using var stream = File.OpenRead(source.FilePath);
            if (source.Size.Width >= source.Size.Height && source.Size.Width > maxSide)
            {
                return Bitmap.DecodeToWidth(stream, maxSide);
            }
            return source.Size.Height > maxSide ? Bitmap.DecodeToHeight(stream, maxSide) : new Bitmap(stream);
        }
        catch
        {
            using var image = new MagickImage(source.FilePath);
            image.AutoOrient();
            image.Thumbnail(new MagickGeometry(maxSide, maxSide) { Greater = true });
            using var stream = new MemoryStream();
            image.Write(stream, MagickFormat.Png);
            stream.Position = 0;
            return new Bitmap(stream);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        (PreviewImage.Source as Bitmap)?.Dispose();
        DeleteTemporaryFiles();
        base.OnClosed(e);
    }

    private sealed record SourceImage(
        string FilePath,
        string Identity,
        string DisplayName,
        bool IsUrlSource,
        ImageSize Size)
    {
        public string OriginLabel => IsUrlSource ? "網址" : "本機";

        public static SourceImage FromLocalFile(string path, ImageSize size)
        {
            var fileName = Path.GetFileName(path);
            return new SourceImage(path, path, fileName, false, size);
        }

        public static SourceImage FromUrl(string tempPath, string url, string displayName, ImageSize size)
        {
            return new SourceImage(tempPath, url, displayName, true, size);
        }
    }

    private readonly record struct ImageSize(int Width, int Height);

    private readonly record struct DownloadedImage(string TempPath, Uri SourceUri);
}
