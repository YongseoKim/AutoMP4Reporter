using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;

namespace AutoMp4Reporter;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void Button_Click(object sender, RoutedEventArgs e)
    {
        Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog();

        string videoPath = System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyVideos);
        openFileDialog.InitialDirectory = videoPath;

        openFileDialog.Filter = "Video File (*.mp4;*.avi;*.mkv)|*.mp4;*.avi;*.mkv|all files (*.*)|*.*";
        openFileDialog.Title = "Select Video File";

        if (openFileDialog.ShowDialog() == true)
        {
            txtVideoPath.Text = openFileDialog.FileName;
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
            txtTranscript.Text = FormatTranscript(lines);
            if (lines.Count == 0)
            {
                MessageBox.Show(this, "Whisper did not return any speech.", "Create Report", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            Log("Transcript ready. Writing the report...");
            var language = (cboLanguage.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "English";
            var written = await ReportWriter.WriteAsync(lines, language, Log, CancellationToken.None);
            if (string.IsNullOrWhiteSpace(written.Summary))
            {
                MessageBox.Show(this, "The report model did not return any text.\nSee:\n" + logPath, "Create Report", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Log("Report ready. Choosing one frame...");
            var image = await ChooseCoverAsync(ffmpeg, videoPath, extracted.AudioPath, mediaDirectory, written.Summary, Log);
            ReportDocx.Create(saveDialog.FileName, image, written.Summary);
            Log(image is null ? "Saved the report without an image." : "Saved the report with one image.");
            txtTranscript.Text = FormatTranscript(lines);
            MessageBox.Show(
                this,
                (image is null ? "Saved the report without an image:\n" : "Saved the report with one image:\n") + saveDialog.FileName,
                "Create Report",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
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

    void ShowStatus(string message)
    {
        Dispatcher.Invoke(() => txtTranscript.Text = message);
    }

    static string FormatTranscript(IReadOnlyList<TranscriptLine> lines)
    {
        return string.Join(
            Environment.NewLine,
            lines.Select(line => $"{line.Start:hh\\:mm\\:ss} – {line.End:hh\\:mm\\:ss}  {line.Text}"));
    }

}