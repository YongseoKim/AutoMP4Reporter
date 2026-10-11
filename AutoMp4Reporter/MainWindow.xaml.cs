using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AutoMp4Reporter;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    string? reportPath;
    string? sourceVideoPath;
    string? mediaDirectory;
    bool loadingDocument;

    public MainWindow()
    {
        InitializeComponent();
    }

    private async void Button_Click(object sender, RoutedEventArgs e)
    {
        Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog();

        string videoPath = System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyVideos);
        openFileDialog.InitialDirectory = videoPath;

        openFileDialog.Filter = "Video File (*.mp4;*.avi;*.mkv)|*.mp4;*.avi;*.mkv|all files (*.*)|*.*";
        openFileDialog.Title = "Select Video File";

        if (openFileDialog.ShowDialog() == true)
        {
            txtVideoPath.Text = openFileDialog.FileName;
            await RefreshParagraphChoicesAsync(openFileDialog.FileName);
        }
    }

    private async void CreateReport_Click(object sender, RoutedEventArgs e)
    {
        var videoPath = txtVideoPath.Text.Trim();
        if (!System.IO.File.Exists(videoPath))
        {
            MessageBox.Show(this, "Select a video file first.", "Create Report", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await RefreshParagraphChoicesAsync(videoPath);
        var paragraphCount = 1;
        if (int.TryParse((cboParagraphs.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var selectedCount))
        {
            paragraphCount = selectedCount;
        }

        var saveDialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save report",
            Filter = "Word document (*.docx)|*.docx",
            FileName = System.IO.Path.GetFileNameWithoutExtension(videoPath) + ".docx",
            DefaultExt = ".docx",
            AddExtension = true
        };

        if (saveDialog.ShowDialog(this) != true)
        {
            return;
        }

        btnCreateReport.IsEnabled = false;
        ClearPreview();
        try
        {
            ShowStatus("Extracting audio...");
            var ffmpeg = FfmpegExtractor.FindExecutable();
            if (ffmpeg is null)
            {
                MessageBox.Show(this, "ffmpeg.exe was not found next to the application.", "Create Report", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var mediaDirectory = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(saveDialog.FileName)!,
                System.IO.Path.GetFileNameWithoutExtension(saveDialog.FileName) + "_media");
            var logPath = System.IO.Path.Combine(mediaDirectory, "progress.log");
            void Log(string message)
            {
                ShowStatus(message);
                try
                {
                    System.IO.File.AppendAllText(
                        logPath,
                        DateTime.Now.ToString("HH:mm:ss") + "  " + message.Replace("\r\n", " | ").Replace("\n", " | ") + Environment.NewLine);
                }
                catch (System.IO.IOException)
                {
                }
            }

            var extracted = await FfmpegExtractor.ExtractAsync(ffmpeg, videoPath, mediaDirectory);
            if (!extracted.Success)
            {
                Log(extracted.Error);
                MessageBox.Show(this, extracted.Error, "Create Report", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Log("Audio ready. Transcribing with Whisper...");
            var lines = await WhisperTranscriber.TranscribeAsync(extracted.AudioPath, Log, CancellationToken.None);
            if (lines.Count == 0)
            {
                MessageBox.Show(this, "Whisper did not return any speech.", "Create Report", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            Log("Transcript ready. Writing the report...");
            var language = (cboLanguage.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "English";
            var written = await ReportWriter.WriteAsync(lines, language, paragraphCount, Log, CancellationToken.None);
            if (string.IsNullOrWhiteSpace(written.Summary))
            {
                MessageBox.Show(this, "The report model did not return any text.\nSee:\n" + logPath, "Create Report", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Log("Report ready. Choosing one frame...");
            var image = await ChooseCoverAsync(ffmpeg, videoPath, extracted.AudioPath, mediaDirectory, written.Summary, Log);
            ReportDocx.Create(saveDialog.FileName, image, written.Summary);
            reportPath = saveDialog.FileName;
            sourceVideoPath = videoPath;
            this.mediaDirectory = mediaDirectory;
            ShowDocument(saveDialog.FileName);
            ShowStatus(image is null
                ? "Saved the report without an image. " + saveDialog.FileName
                : "Saved the report with one image. " + saveDialog.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Create Report", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            btnCreateReport.IsEnabled = true;
        }
    }

    static async Task<string?> ChooseCoverAsync(
        string ffmpeg,
        string videoPath,
        string audioPath,
        string mediaDirectory,
        string reportText,
        Action<string> log)
    {
        try
        {
            var previews = await FfmpegExtractor.SamplePreviewsAsync(ffmpeg, videoPath, audioPath, mediaDirectory);
            var chosen = await ClipRanker.ChooseAsync(
                previews.Select(preview => preview.Path).ToList(),
                FirstParagraph(reportText),
                log,
                CancellationToken.None);
            var match = previews.FirstOrDefault(preview => preview.Path == chosen);
            if (chosen is null)
            {
                return null;
            }

            var cover = await FfmpegExtractor.CaptureCoverAsync(ffmpeg, videoPath, match.Seconds, mediaDirectory);
            return cover ?? chosen;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log("Could not choose a frame (" + ex.Message + ").");
            return null;
        }
    }

    static string FirstParagraph(string report)
    {
        foreach (var block in report.Replace("\r\n", "\n").Split("\n\n"))
        {
            var text = block.Trim();
            if (text.Length > 0)
            {
                return text;
            }
        }

        return report.Trim();
    }

    async Task RefreshParagraphChoicesAsync(string videoPath)
    {
        var max = 1;
        var ffmpeg = FfmpegExtractor.FindExecutable();
        if (ffmpeg is not null && System.IO.File.Exists(videoPath))
        {
            var duration = await FfmpegExtractor.ProbeDurationAsync(ffmpeg, videoPath);
            if (duration is not null)
            {
                max = FfmpegExtractor.MaxParagraphs(duration.Value);
            }
        }

        var selected = 1;
        if (int.TryParse((cboParagraphs.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var current))
        {
            selected = current;
        }

        cboParagraphs.Items.Clear();
        for (var count = 1; count <= max; count++)
        {
            cboParagraphs.Items.Add(new ComboBoxItem { Content = count.ToString() });
        }

        cboParagraphs.SelectedIndex = Math.Clamp(selected, 1, max) - 1;
    }

    void ClearPreview()
    {
        reportPath = null;
        sourceVideoPath = null;
        mediaDirectory = null;
        previewContent.Children.Clear();
        previewScroll.Visibility = Visibility.Collapsed;
        txtPlaceholder.Visibility = Visibility.Visible;
        txtPlaceholder.Text = "Creating the report...";
    }

    void ShowDocument(string path, bool scrollToTop = true)
    {
        loadingDocument = true;
        var view = ReportDocx.Read(path);
        previewContent.Children.Clear();
        if (view.Image is { Length: > 0 })
        {
            var picture = new Image
            {
                Source = LoadImage(view.Image),
                MaxWidth = 576,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left,
                Cursor = Cursors.Hand,
                ToolTip = "Double-click to choose another frame.",
                Margin = new Thickness(0, 0, 0, 28)
            };
            picture.MouseLeftButtonDown += Image_MouseLeftButtonDown;
            previewContent.Children.Add(picture);
        }

        foreach (var paragraph in view.Paragraphs)
        {
            var editor = new TextBox
            {
                Text = paragraph,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = false,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Padding = new Thickness(0),
                FontFamily = new FontFamily("Malgun Gothic"),
                FontSize = 15,
                Foreground = Brushes.Black,
                CaretBrush = Brushes.Black,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 0, 14),
                SpellCheck = { IsEnabled = false }
            };
            editor.TextChanged += Paragraph_TextChanged;
            previewContent.Children.Add(editor);
        }

        txtPlaceholder.Visibility = Visibility.Collapsed;
        previewScroll.Visibility = Visibility.Visible;
        if (scrollToTop)
        {
            previewScroll.ScrollToTop();
        }

        loadingDocument = false;
    }

    void Paragraph_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (loadingDocument || reportPath is null)
        {
            return;
        }

        var paragraphs = previewContent.Children
            .OfType<TextBox>()
            .Select(box => box.Text.Trim())
            .Where(text => text.Length > 0)
            .ToList();
        try
        {
            ReportDocx.ReplaceParagraphs(reportPath, paragraphs);
        }
        catch (IOException ex)
        {
            txtStatus.Text = ex.Message;
        }
    }

    async void Image_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2)
        {
            return;
        }

        e.Handled = true;
        await ChangeImageAsync();
    }

    async Task ChangeImageAsync()
    {
        if (reportPath is null || mediaDirectory is null)
        {
            return;
        }

        var framesDirectory = Path.Combine(mediaDirectory, "frames");
        if (!Directory.Exists(framesDirectory))
        {
            MessageBox.Show(this, "The frame folder was not found.", "Report image", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a report image",
            InitialDirectory = framesDirectory,
            Filter = "JPEG image (*.jpg;*.jpeg)|*.jpg;*.jpeg",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var imagePath = dialog.FileName;
        var preview = Regex.Match(Path.GetFileName(imagePath), @"^preview_(\d+)\.jpe?g$", RegexOptions.IgnoreCase);
        if (preview.Success
            && sourceVideoPath is not null
            && File.Exists(sourceVideoPath)
            && int.TryParse(preview.Groups[1].Value, out var index))
        {
            var ffmpeg = FfmpegExtractor.FindExecutable();
            var audioPath = Path.Combine(mediaDirectory, "audio.wav");
            if (ffmpeg is not null && FfmpegExtractor.TryPreviewSeconds(audioPath, index, out var seconds))
            {
                ShowStatus("Updating the report image...");
                var cover = await FfmpegExtractor.CaptureCoverAsync(ffmpeg, sourceVideoPath, seconds, mediaDirectory);
                if (cover is not null)
                {
                    imagePath = cover;
                }
            }
        }

        ReportDocx.ReplaceImage(reportPath, imagePath);
        ShowDocument(reportPath, scrollToTop: false);
        ShowStatus("Updated the report image. " + reportPath);
    }

    static BitmapImage LoadImage(byte[] bytes)
    {
        var image = new BitmapImage();
        using var stream = new MemoryStream(bytes);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    void ShowStatus(string message)
    {
        Dispatcher.Invoke(() =>
        {
            txtStatus.Text = message;
            if (previewScroll.Visibility != Visibility.Visible)
            {
                txtPlaceholder.Text = message;
            }
        });
    }

}