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
            BlankDocx.Create(saveDialog.FileName);

            var ffmpeg = FfmpegExtractor.FindExecutable();
            if (ffmpeg is null)
            {
                MessageBox.Show(
                    this,
                    "Saved a blank report:\n" + saveDialog.FileName + "\n\nffmpeg was not found on PATH, so the wav file and keyframes were not created.",
                    "Create Report",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var mediaDirectory = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(saveDialog.FileName)!,
                System.IO.Path.GetFileNameWithoutExtension(saveDialog.FileName) + "_media");
            var extracted = await FfmpegExtractor.ExtractAsync(ffmpeg, videoPath, mediaDirectory);
            var detail = extracted.Success
                ? "Audio:\n" + extracted.AudioPath + "\n\nKeyframes: " + extracted.KeyframeCount + "\n" + extracted.FramesDirectory
                : extracted.Error;
            MessageBox.Show(
                this,
                "Saved a blank report:\n" + saveDialog.FileName + "\n\n" + detail,
                "Create Report",
                MessageBoxButton.OK,
                extracted.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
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
}