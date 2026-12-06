using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ShapeRectangle = System.Windows.Shapes.Rectangle;

namespace AutoMp4Reporter;

enum AppPage
{
    Home,
    Text,
    Video
}

sealed class UploadedVideo
{
    public UploadedVideo(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        FileName = System.IO.Path.GetFileName(Path);
        Directory = System.IO.Path.GetDirectoryName(Path) ?? "";
    }

    public string Path { get; }
    public string FileName { get; }
    public string Directory { get; }
}

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    string? reportPath;
    string? sourceVideoPath;
    string? editedVideoPath;
    string? mediaDirectory;
    SceneKeepPlan? keepPlan;
    bool keepPlanHasAudio;
    List<VideoEditJob>? editJobs;
    AppPage currentPage = AppPage.Home;
    bool loadingDocument;
    bool rewriting;
    PhoneReceiver? phoneServer;
    TextBox? rewriteEditor;
    int rewriteStart;
    int rewriteLength;
    string rewriteSelected = "";
    MediaElement? previewPlayer;
    DispatcherTimer? previewTimer;
    DispatcherTimer? sourceTimer;
    TextBlock? previewTimeLabel;
    IReadOnlyList<KeepRange> previewKeeps = [];
    bool previewPlayingKeeps;
    bool previewIsPlaying;
    bool sourceIsPlaying;
    bool sourceSeekDragging;
    bool uiReady;
    bool selectingVideo;
    string? loadedSourcePath;
    readonly ObservableCollection<UploadedVideo> uploadedVideos = [];

    readonly record struct PreparedSpeech(
        string Ffmpeg,
        string AudioPath,
        IReadOnlyList<TranscriptLine> Lines,
        Action<string> Log);

    public MainWindow()
    {
        InitializeComponent();
        sourceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        sourceTimer.Tick += (_, _) => UpdateSourcePlayback();
        lstVideos.ItemsSource = uploadedVideos;
        uiReady = true;
        Closed += (_, _) =>
        {
            StopSourcePlayer();
            StopPreviewPlayer();
            phoneServer?.Dispose();
        };
        ShowPage(AppPage.Home);
        RefreshVideoListPanel();
    }

    private async void Phone_Click(object sender, RoutedEventArgs e)
    {
        btnPhone.IsEnabled = false;
        try
        {
            phoneServer ??= await PhoneReceiver.StartAsync(path =>
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    AddUploadedVideos([path], selectLast: true);
                    txtStatus.Text = "Video received from the phone.";
                });
            });
            RenderOptions.SetBitmapScalingMode(imgQr, BitmapScalingMode.NearestNeighbor);
            imgQr.Source = LoadImage(phoneServer.QrCode);
            txtPhoneUrl.Text = phoneServer.Address;
            phonePanel.Visibility = Visibility.Visible;
            txtStatus.Text = "Scan the QR code with a phone on the same Wi-Fi.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Phone", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            btnPhone.IsEnabled = true;
        }
    }

    private void Button_Click(object sender, RoutedEventArgs e)
    {
        var openFileDialog = new Microsoft.Win32.OpenFileDialog
        {
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Filter = "Video File (*.mp4;*.avi;*.mkv)|*.mp4;*.avi;*.mkv|all files (*.*)|*.*",
            Title = "Select Video Files",
            Multiselect = true
        };

        if (openFileDialog.ShowDialog() == true)
        {
            AddUploadedVideos(openFileDialog.FileNames, selectLast: true);
        }
    }

    void Videos_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!uiReady || selectingVideo)
        {
            return;
        }

        if (lstVideos.SelectedItem is UploadedVideo video)
        {
            LoadSourceVideo(video.Path);
        }
    }

    void RemoveVideo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: UploadedVideo video })
        {
            return;
        }

        var wasSelected = ReferenceEquals(lstVideos.SelectedItem, video)
            || string.Equals(sourceVideoPath, video.Path, StringComparison.OrdinalIgnoreCase);
        uploadedVideos.Remove(video);
        RefreshVideoListPanel();

        if (!wasSelected)
        {
            return;
        }

        if (uploadedVideos.Count > 0)
        {
            SelectUploadedVideo(uploadedVideos[^1]);
            return;
        }

        selectingVideo = true;
        lstVideos.SelectedItem = null;
        selectingVideo = false;
        LoadSourceVideo("");
        ShowStatus("Upload a video to begin.");
    }

    void AddUploadedVideos(IEnumerable<string> paths, bool selectLast)
    {
        UploadedVideo? lastAdded = null;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(path);
            var existing = uploadedVideos.FirstOrDefault(item =>
                string.Equals(item.Path, fullPath, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                lastAdded = existing;
                continue;
            }

            lastAdded = new UploadedVideo(fullPath);
            uploadedVideos.Add(lastAdded);
        }

        RefreshVideoListPanel();
        if (selectLast && lastAdded is not null)
        {
            SelectUploadedVideo(lastAdded);
        }
    }

    void SelectUploadedVideo(UploadedVideo video)
    {
        selectingVideo = true;
        lstVideos.SelectedItem = video;
        selectingVideo = false;
        lstVideos.ScrollIntoView(video);
        LoadSourceVideo(video.Path);
    }

    void RefreshVideoListPanel()
    {
        var hasVideos = uploadedVideos.Count > 0;
        txtVideoListEmpty.Visibility = hasVideos ? Visibility.Collapsed : Visibility.Visible;
        lstVideos.Visibility = hasVideos ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GoText_Click(object sender, RoutedEventArgs e) => ShowPage(AppPage.Text);

    private void GoVideo_Click(object sender, RoutedEventArgs e) => ShowPage(AppPage.Video);

    private void Back_Click(object sender, RoutedEventArgs e) => ShowPage(AppPage.Home);

    private async void CreateReport_Click(object sender, RoutedEventArgs e)
    {
        await CreateOutputAsync();
    }

    private async void PlanClips_Click(object sender, RoutedEventArgs e)
    {
        const string title = "Prepare Edit";
        var paths = OrderedUploadPaths();
        if (paths.Count == 0)
        {
            MessageBox.Show(this, "Upload video files first.", title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var language = SelectedVideoLanguage();
        SetBusy(true);
        ShowStatus(paths.Count == 1
            ? "Preparing edit: core scenes, captions, then cut plan..."
            : "Preparing " + paths.Count + " videos: core scenes, captions, then cut plan...");
        try
        {
            var analyses = new List<(string SourcePath, string WorkDirectory, string Ffmpeg, IReadOnlyList<TranscriptLine> Lines, IReadOnlyList<TranscriptScene> Scenes, VideoProbe Probe, double Duration)>();
            for (var index = 0; index < paths.Count; index++)
            {
                var sourcePath = paths[index];
                var workDirectory = Path.Combine(
                    Path.GetDirectoryName(sourcePath)!,
                    Path.GetFileNameWithoutExtension(sourcePath) + "_edit_media");
                Directory.CreateDirectory(workDirectory);
                ShowStatus("Transcribing video " + (index + 1) + " of " + paths.Count + "...");
                var prepared = await LoadSpeechAsync(sourcePath, workDirectory, title);
                if (prepared is null)
                {
                    return;
                }

                ShowStatus("Planning scenes for video " + (index + 1) + " of " + paths.Count + "...");
                var scenes = await SceneParagraphPlanner.PlanForEditingAsync(
                    prepared.Value.Ffmpeg,
                    sourcePath,
                    prepared.Value.Lines,
                    prepared.Value.Log,
                    CancellationToken.None);
                var probe = await FfmpegExtractor.ProbeAsync(prepared.Value.Ffmpeg, sourcePath);
                var duration = probe.DurationSeconds;
                if (duration <= 0 && prepared.Value.Lines.Count > 0)
                {
                    duration = prepared.Value.Lines.Max(line => line.End.TotalSeconds) + 0.25;
                }

                analyses.Add((sourcePath, workDirectory, prepared.Value.Ffmpeg, prepared.Value.Lines, scenes, probe, duration));
            }

            var overallContext = MultiVideoContext.BuildOverallContext(
                analyses.Select(item => (Path.GetFileName(item.SourcePath), item.Lines)).ToList());
            var jobs = new List<VideoEditJob>();
            for (var index = 0; index < analyses.Count; index++)
            {
                var item = analyses[index];
                ShowStatus("Marking core KEEP scenes for video " + (index + 1) + " of " + analyses.Count + "...");
                var planPath = Path.Combine(item.WorkDirectory, "keep_plan.json");
                var plan = await SceneKeepPlanner.PlanAsync(
                    item.Scenes,
                    item.Duration,
                    ShowStatus,
                    CancellationToken.None,
                    planPath,
                    item.Ffmpeg,
                    item.SourcePath,
                    item.WorkDirectory,
                    overallContext);
                if (plan.Scenes.Count == 0)
                {
                    MessageBox.Show(
                        this,
                        "No scenes were found for editing in:\n" + item.SourcePath,
                        title,
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                if (plan.Keeps.Count == 0)
                {
                    MessageBox.Show(
                        this,
                        "No keep ranges were selected for:\n" + item.SourcePath,
                        title,
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                var keepScenes = plan.Scenes.Where(scene => scene.Keep).ToList();
                ShowStatus("Writing captions for video " + (index + 1) + " of " + analyses.Count + "...");
                var captions = await CaptionWriter.WriteAsync(
                    keepScenes,
                    language,
                    ShowStatus,
                    CancellationToken.None,
                    overallContext);
                if (captions.Count == 0)
                {
                    MessageBox.Show(
                        this,
                        "No captions were written for:\n" + item.SourcePath,
                        title,
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                var subtitledPath = Path.Combine(
                    item.WorkDirectory,
                    Path.GetFileNameWithoutExtension(item.SourcePath) + "_subtitled.mp4");
                var assPath = Path.Combine(
                    item.WorkDirectory,
                    Path.GetFileNameWithoutExtension(item.SourcePath) + "_subtitled.ass");
                ShowStatus("Burning written captions for video " + (index + 1) + " of " + analyses.Count + "...");
                var burned = await SceneSubtitler.BurnCaptionsAsync(
                    item.Ffmpeg,
                    item.SourcePath,
                    captions,
                    subtitledPath,
                    assPath,
                    ShowStatus,
                    CancellationToken.None,
                    item.Duration,
                    item.Probe.Width,
                    item.Probe.Height);
                if (!burned.Success)
                {
                    MessageBox.Show(this, burned.Error, title, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                jobs.Add(new VideoEditJob(
                    subtitledPath,
                    item.WorkDirectory,
                    plan,
                    item.Probe.HasAudio,
                    item.SourcePath));
            }

            editJobs = jobs;
            editedVideoPath = null;
            mediaDirectory = jobs[0].WorkDirectory;
            ApplyEditJob(jobs[0], showHint: true);
            confirmBar.Visibility = Visibility.Visible;
            var keepSeconds = jobs.Sum(job => job.Plan.KeepSeconds);
            var totalSeconds = jobs.Sum(job => job.Plan.DurationSeconds);
            ShowStatus(jobs.Count == 1
                ? "Core captions ready (" + language + "). "
                    + SceneKeepPlanner.Clock(TimeSpan.FromSeconds(keepSeconds))
                    + " will be kept from "
                    + SceneKeepPlanner.Clock(TimeSpan.FromSeconds(totalSeconds))
                    + ". Review DROP ranges, then Confirm Cut."
                : "Core captions ready on " + jobs.Count + " videos (" + language + "). "
                    + SceneKeepPlanner.Clock(TimeSpan.FromSeconds(keepSeconds))
                    + " will be kept from "
                    + SceneKeepPlanner.Clock(TimeSpan.FromSeconds(totalSeconds))
                    + ". Review DROP ranges, then Confirm Cut.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void ConfirmEdit_Click(object sender, RoutedEventArgs e)
    {
        const string title = "Confirm Cut";
        var jobs = editJobs;
        if (jobs is null || jobs.Count == 0)
        {
            MessageBox.Show(this, "Run Prepare Edit first.", title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (jobs.Any(job => job.Plan.Keeps.Count == 0))
        {
            MessageBox.Show(this, "No keep ranges were selected for cutting.", title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var firstSource = string.IsNullOrWhiteSpace(jobs[0].SourcePath) ? jobs[0].VideoPath : jobs[0].SourcePath;
        var saveDialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save edited video",
            Filter = "MP4 video (*.mp4)|*.mp4",
            FileName = (jobs.Count == 1
                ? Path.GetFileNameWithoutExtension(firstSource)
                : Path.GetFileNameWithoutExtension(firstSource) + "_sequence") + "_edited.mp4",
            DefaultExt = ".mp4",
            AddExtension = true,
            InitialDirectory = Path.GetDirectoryName(firstSource)
        };
        if (saveDialog.ShowDialog(this) != true)
        {
            return;
        }

        foreach (var job in jobs)
        {
            var saveFull = Path.GetFullPath(saveDialog.FileName);
            if (string.Equals(Path.GetFullPath(job.VideoPath), saveFull, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(job.SourcePath)
                    && string.Equals(Path.GetFullPath(job.SourcePath), saveFull, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(this, "Choose a different file from the source or subtitled videos.", title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }

        var ffmpeg = FfmpegExtractor.FindExecutable();
        if (ffmpeg is null)
        {
            MessageBox.Show(this, "ffmpeg.exe was not found next to the application.", title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusy(true);
        ShowStatus("Cutting keep clips...");
        try
        {
            var cutPaths = new List<string>();
            var tempDirectory = Path.Combine(
                Path.GetDirectoryName(saveDialog.FileName)!,
                Path.GetFileNameWithoutExtension(saveDialog.FileName) + "_parts");
            Directory.CreateDirectory(tempDirectory);
            for (var index = 0; index < jobs.Count; index++)
            {
                var job = jobs[index];
                var partPath = jobs.Count == 1
                    ? saveDialog.FileName
                    : Path.Combine(tempDirectory, "part_" + index.ToString("00") + ".mp4");
                ShowStatus("Cutting video " + (index + 1) + " of " + jobs.Count + "...");
                var cut = await FfmpegExtractor.CutKeepRangesAsync(
                    ffmpeg,
                    job.VideoPath,
                    job.Plan.Keeps,
                    partPath,
                    job.HasAudio,
                    job.Plan.KeepSeconds,
                    ShowStatus);
                if (!cut.Success)
                {
                    MessageBox.Show(this, cut.Error, title, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                cutPaths.Add(partPath);
            }

            if (cutPaths.Count > 1)
            {
                var joined = await FfmpegExtractor.ConcatVideosAsync(
                    ffmpeg,
                    cutPaths,
                    saveDialog.FileName,
                    ShowStatus);
                if (!joined.Success)
                {
                    MessageBox.Show(this, joined.Error, title, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            editedVideoPath = saveDialog.FileName;
            sourceVideoPath = saveDialog.FileName;
            editJobs = null;
            keepPlan = null;
            ClearDropTrack();
            btnConfirmEdit.IsEnabled = false;
            confirmBar.Visibility = Visibility.Collapsed;
            txtVideoHint.Text = jobs.Count > 1
                ? "Edited sequence ready. Written captions stay on KEEP scenes; DROP ranges were removed per video, then joined in list order."
                : "Edited video ready. Written captions stay on KEEP scenes; DROP ranges were removed.";
            PlaySourcePath(editedVideoPath);
            ShowStatus("Saved edited video. " + editedVideoPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    async Task CreateOutputAsync()
    {
        const string title = "Create Text";
        var paths = OrderedUploadPaths();
        if (paths.Count == 0)
        {
            MessageBox.Show(this, "Upload video files first.", title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var saveDialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save text",
            Filter = "Word document (*.docx)|*.docx",
            FileName = (paths.Count == 1
                ? Path.GetFileNameWithoutExtension(paths[0])
                : Path.GetFileNameWithoutExtension(paths[0]) + "_sequence") + ".docx",
            DefaultExt = ".docx",
            AddExtension = true
        };

        if (saveDialog.ShowDialog(this) != true)
        {
            return;
        }

        var mediaDirectory = Path.Combine(
            Path.GetDirectoryName(saveDialog.FileName)!,
            Path.GetFileNameWithoutExtension(saveDialog.FileName) + "_media");
        SetBusy(true);
        ClearDocumentPreview("Creating text...");
        try
        {
            var coverSources = new List<SceneCoverSource>();
            var contextParts = new List<(string FileName, IReadOnlyList<TranscriptLine> Lines)>();
            string? ffmpeg = null;
            Action<string> log = ShowStatus;

            for (var index = 0; index < paths.Count; index++)
            {
                var videoPath = paths[index];
                var videoMedia = Path.Combine(mediaDirectory, "video_" + index.ToString("00"));
                ShowStatus("Analyzing video " + (index + 1) + " of " + paths.Count + "...");
                var prepared = await LoadSpeechAsync(videoPath, videoMedia, title);
                if (prepared is null)
                {
                    return;
                }

                ffmpeg = prepared.Value.Ffmpeg;
                log = prepared.Value.Log;
                contextParts.Add((Path.GetFileName(videoPath), prepared.Value.Lines));
                var scenes = await SceneParagraphPlanner.PlanAsync(
                    prepared.Value.Ffmpeg,
                    videoPath,
                    prepared.Value.Lines,
                    prepared.Value.Log,
                    CancellationToken.None);
                foreach (var scene in scenes)
                {
                    coverSources.Add(new SceneCoverSource(videoPath, scene));
                }
            }

            if (ffmpeg is null || coverSources.Count == 0)
            {
                MessageBox.Show(this, "No scenes were found for writing.", title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var overallContext = MultiVideoContext.BuildOverallContext(contextParts);
            var scenesInOrder = coverSources.Select(item => item.Scene).ToList();
            log("Transcript ready. Writing the text from automatic paragraphs...");
            var language = SelectedTextLanguage();
            var template = SelectedTemplate();
            var written = await ReportWriter.WriteAsync(
                scenesInOrder,
                language,
                log,
                CancellationToken.None,
                overallContext);
            if (written.Sections.Count == 0 || written.Sections.All(section => section.Body.Length == 0 && section.Title.Length == 0))
            {
                MessageBox.Show(this, "The report model did not return any text.\nSee:\n" + Path.Combine(mediaDirectory, "progress.log"), title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            log("Text ready. Capturing a frame for each paragraph...");
            var images = await CaptureSceneCoversAsync(ffmpeg, mediaDirectory, coverSources, log);
            ReportDocx.Create(saveDialog.FileName, images, written.Sections, template);
            reportPath = saveDialog.FileName;
            this.mediaDirectory = mediaDirectory;
            sourceVideoPath = paths[0];
            ShowDocument(saveDialog.FileName);
            var imageCount = images.Count(path => !string.IsNullOrWhiteSpace(path));
            ShowStatus((imageCount == 0
                ? "Saved without an image. "
                : "Saved with " + imageCount + (imageCount == 1 ? " image. " : " images. "))
                + (paths.Count > 1 ? paths.Count + " videos merged in list order. " : "")
                + saveDialog.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    IReadOnlyList<string> OrderedUploadPaths()
    {
        var paths = uploadedVideos
            .Select(item => item.Path)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count > 0)
        {
            return paths;
        }

        var selected = SelectedVideoPath();
        return selected is null ? [] : [selected];
    }

    void ApplyEditJob(VideoEditJob job, bool showHint)
    {
        keepPlan = job.Plan;
        keepPlanHasAudio = job.HasAudio;
        sourceVideoPath = job.VideoPath;
        mediaDirectory = job.WorkDirectory;
        PlaySourcePath(job.VideoPath);
        videoPanel.Visibility = Visibility.Visible;
        SetPlaceholderVisible(false);
        DrawDropTrack();
        btnConfirmEdit.IsEnabled = CanConfirmEdit();
        if (showHint)
        {
            txtVideoHint.Text = editJobs is { Count: > 1 }
                ? "Written captions are on KEEP scenes. Gray DROP ranges will be removed per video on Confirm, then joined in list order."
                : "Written captions are on KEEP scenes. Gray DROP ranges will be removed when you Confirm Cut.";
        }
    }

    bool CanConfirmEdit()
        => editJobs is { Count: > 0 }
            && editedVideoPath is null
            && editJobs.All(job => job.Plan.Keeps.Count > 0)
            && (editJobs.Count > 1 || editJobs.Any(job => job.Plan.Scenes.Any(scene => !scene.Keep)));

    VideoEditJob? FindEditJob(string path)
    {
        if (editJobs is null || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(path);
        foreach (var job in editJobs)
        {
            if (string.Equals(job.VideoPath, fullPath, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(job.SourcePath)
                    && string.Equals(Path.GetFullPath(job.SourcePath), fullPath, StringComparison.OrdinalIgnoreCase)))
            {
                return job;
            }
        }

        return null;
    }

    string? SelectedVideoPath()
    {
        if (!string.IsNullOrWhiteSpace(sourceVideoPath) && File.Exists(sourceVideoPath))
        {
            return sourceVideoPath;
        }

        if (lstVideos.SelectedItem is UploadedVideo selected && File.Exists(selected.Path))
        {
            return selected.Path;
        }

        return uploadedVideos.Select(item => item.Path).FirstOrDefault(File.Exists);
    }

    void ShowPage(AppPage page)
    {
        currentPage = page;
        homePage.Visibility = page == AppPage.Home ? Visibility.Visible : Visibility.Collapsed;
        textPage.Visibility = page == AppPage.Text ? Visibility.Visible : Visibility.Collapsed;
        videoPage.Visibility = page == AppPage.Video ? Visibility.Visible : Visibility.Collapsed;

        if (page == AppPage.Home)
        {
            confirmBar.Visibility = Visibility.Collapsed;
            previewScroll.Visibility = Visibility.Collapsed;
            rewritePanel.Visibility = Visibility.Collapsed;
            if (!string.IsNullOrWhiteSpace(sourceVideoPath) && File.Exists(sourceVideoPath))
            {
                PlaySourcePath(sourceVideoPath);
                videoPanel.Visibility = Visibility.Visible;
                SetPlaceholderVisible(false);
                txtVideoHint.Text = "";
            }
            else
            {
                videoPanel.Visibility = Visibility.Collapsed;
                SetPlaceholderVisible(true);
                txtPlaceholder.Text = "Upload a video to preview it here.";
            }

            ShowStatus("Choose Text or Video.");
            return;
        }

        if (page == AppPage.Text)
        {
            confirmBar.Visibility = Visibility.Collapsed;
            videoPanel.Visibility = Visibility.Collapsed;
            ClearDropTrack();
            if (previewScroll.Visibility != Visibility.Visible)
            {
                SetPlaceholderVisible(true);
                txtPlaceholder.Text = "Create Text to preview the document here.";
            }

            ShowStatus("Choose a template, then Create Text.");
            return;
        }

        // Video page
        previewScroll.Visibility = Visibility.Collapsed;
        rewritePanel.Visibility = Visibility.Collapsed;
        SetPlaceholderVisible(false);
        var playback = !string.IsNullOrWhiteSpace(editedVideoPath) && File.Exists(editedVideoPath)
            ? editedVideoPath
            : SelectedVideoPath();
        if (!string.IsNullOrWhiteSpace(playback) && File.Exists(playback))
        {
            PlaySourcePath(playback);
            videoPanel.Visibility = Visibility.Visible;
        }

        confirmBar.Visibility = editJobs is { Count: > 0 } && editedVideoPath is null
            ? Visibility.Visible
            : Visibility.Collapsed;
        btnConfirmEdit.IsEnabled = CanConfirmEdit();
        if (editJobs is { Count: > 0 } && editedVideoPath is null)
        {
            var job = FindEditJob(playback ?? "") ?? editJobs[0];
            ApplyEditJob(job, showHint: true);
        }
        else if (editedVideoPath is not null)
        {
            ClearDropTrack();
            txtVideoHint.Text = "Edited video ready. Subtitles were burned before the cut.";
        }
        else
        {
            ClearDropTrack();
            txtVideoHint.Text = "Prepare Edit finds core scenes, writes captions in the selected language, then waits for Confirm Cut.";
        }

        ShowStatus("Choose language, Prepare Edit, review DROP ranges, then Confirm Cut.");
    }

    async Task<PreparedSpeech?> LoadSpeechAsync(string videoPath, string mediaDirectory, string title)
    {
        ShowStatus("Extracting audio...");
        var ffmpeg = FfmpegExtractor.FindExecutable();
        if (ffmpeg is null)
        {
            MessageBox.Show(this, "ffmpeg.exe was not found next to the application.", title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        var logPath = Path.Combine(mediaDirectory, "progress.log");
        void Log(string message)
        {
            ShowStatus(message);
            try
            {
                Directory.CreateDirectory(mediaDirectory);
                File.AppendAllText(
                    logPath,
                    DateTime.Now.ToString("HH:mm:ss") + "  " + message.Replace("\r\n", " | ").Replace("\n", " | ") + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }

        var extracted = await FfmpegExtractor.ExtractAsync(ffmpeg, videoPath, mediaDirectory);
        if (!extracted.Success)
        {
            Log(extracted.Error);
            MessageBox.Show(this, extracted.Error, title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        Log("Audio ready. Transcribing with Whisper...");
        var lines = await WhisperTranscriber.TranscribeAsync(extracted.AudioPath, Log, CancellationToken.None);
        if (lines.Count == 0)
        {
            MessageBox.Show(this, "Whisper did not return any speech.", title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        return new PreparedSpeech(ffmpeg, extracted.AudioPath, lines, Log);
    }

    void SetBusy(bool busy)
    {
        var enabled = !busy;
        btnCreateText.IsEnabled = enabled;
        btnPlanClips.IsEnabled = enabled;
        btnConfirmEdit.IsEnabled = enabled && CanConfirmEdit();
        btnGoText.IsEnabled = enabled && HasUploadedVideo();
        btnGoVideo.IsEnabled = enabled && HasUploadedVideo();
        btnBackText.IsEnabled = enabled;
        btnBackVideo.IsEnabled = enabled;
    }

    bool HasUploadedVideo()
        => SelectedVideoPath() is not null;

    void LoadSourceVideo(string path)
    {
        if (!uiReady || sourcePlayer is null || videoPanel is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            StopSourcePlayer();
            sourceVideoPath = null;
            editedVideoPath = null;
            keepPlan = null;
            editJobs = null;
            ClearDropTrack();
            btnGoText.IsEnabled = false;
            btnGoVideo.IsEnabled = false;
            videoPanel.Visibility = Visibility.Collapsed;
            confirmBar.Visibility = Visibility.Collapsed;
            if (currentPage == AppPage.Home && previewScroll.Visibility != Visibility.Visible)
            {
                SetPlaceholderVisible(true);
                txtPlaceholder.Text = "Upload a video to preview it here.";
            }

            return;
        }

        var fullPath = Path.GetFullPath(path);
        var existingJob = FindEditJob(fullPath);
        var pathChanged = existingJob is null
            ? !string.Equals(sourceVideoPath, fullPath, StringComparison.OrdinalIgnoreCase)
            : !string.Equals(sourceVideoPath, existingJob.Value.VideoPath, StringComparison.OrdinalIgnoreCase);
        if (pathChanged)
        {
            editedVideoPath = null;
            if (existingJob is not null)
            {
                ApplyEditJob(existingJob.Value, showHint: currentPage == AppPage.Video);
                confirmBar.Visibility = Visibility.Visible;
                btnGoText.IsEnabled = true;
                btnGoVideo.IsEnabled = true;
                if (currentPage is AppPage.Home or AppPage.Video)
                {
                    ShowStatus("Video ready. Choose Text or Video.");
                }

                return;
            }

            keepPlan = null;
            ClearDropTrack();
            if (editJobs is null)
            {
                confirmBar.Visibility = Visibility.Collapsed;
            }
        }

        sourceVideoPath = fullPath;
        btnGoText.IsEnabled = true;
        btnGoVideo.IsEnabled = true;

        if (currentPage is AppPage.Home or AppPage.Video)
        {
            PlaySourcePath(fullPath);
            videoPanel.Visibility = Visibility.Visible;
            SetPlaceholderVisible(false);
            if (string.IsNullOrWhiteSpace(txtVideoHint.Text))
            {
                txtVideoHint.Text = currentPage == AppPage.Video
                    ? "Prepare Edit finds core scenes, writes captions in the selected language, then waits for Confirm Cut."
                    : "";
            }

            ShowStatus("Video ready. Choose Text or Video.");
        }
    }

    void PlaySourcePath(string path)
    {
        if (sourcePlayer is null || !File.Exists(path))
        {
            return;
        }

        var fullPath = Path.GetFullPath(path);
        if (string.Equals(loadedSourcePath, fullPath, StringComparison.OrdinalIgnoreCase)
            && sourcePlayer.Source is not null)
        {
            return;
        }

        try
        {
            sourceIsPlaying = false;
            sourceSeekDragging = false;
            sourcePlayer.Stop();
            sourcePlayer.Source = new Uri(fullPath);
            loadedSourcePath = fullPath;
            sourceSeek.Value = 0;
            sourceSeek.Maximum = 1;
            btnSourcePlay.Content = "Play";
            txtSourceTime.Text = "00:00:00 / 00:00:00";
            sourceTimer?.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Video Preview", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void DrawDropTrack()
    {
        if (dropTrack is null || keepPlan is null)
        {
            return;
        }

        dropTrack.Children.Clear();
        var plan = keepPlan.Value;
        var width = dropTrack.ActualWidth;
        if (width <= 1 || plan.DurationSeconds <= 0)
        {
            return;
        }

        var keepFill = new ShapeRectangle
        {
            Width = width,
            Height = 10,
            RadiusX = 2,
            RadiusY = 2,
            Fill = new SolidColorBrush(Color.FromRgb(0x2F, 0xCB, 0x8B))
        };
        dropTrack.Children.Add(keepFill);
        Canvas.SetLeft(keepFill, 0);
        Canvas.SetTop(keepFill, 0);

        foreach (var scene in plan.Scenes.Where(scene => !scene.Keep))
        {
            var start = Math.Clamp(scene.Scene.Start.TotalSeconds / plan.DurationSeconds, 0, 1);
            var end = Math.Clamp(scene.Scene.End.TotalSeconds / plan.DurationSeconds, 0, 1);
            if (end <= start)
            {
                continue;
            }

            var rect = new ShapeRectangle
            {
                Width = Math.Max(2, (end - start) * width),
                Height = 10,
                RadiusX = 2,
                RadiusY = 2,
                Fill = new SolidColorBrush(Color.FromRgb(0x5B, 0x64, 0x75)),
                ToolTip = "DROP  " + SceneKeepPlanner.Clock(scene.Scene.Start)
                    + " - " + SceneKeepPlanner.Clock(scene.Scene.End)
            };
            Canvas.SetLeft(rect, start * width);
            Canvas.SetTop(rect, 0);
            dropTrack.Children.Add(rect);
        }
    }

    void ClearDropTrack()
    {
        dropTrack?.Children.Clear();
    }

    void SetPlaceholderVisible(bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (placeholderHost is not null)
        {
            placeholderHost.Visibility = visibility;
        }

        txtPlaceholder.Visibility = visibility;
    }

    void DropTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (keepPlan is not null && editedVideoPath is null && currentPage == AppPage.Video)
        {
            DrawDropTrack();
        }
    }

    void SourcePlay_Click(object sender, RoutedEventArgs e)
    {
        if (sourcePlayer?.Source is null)
        {
            return;
        }

        if (sourceIsPlaying)
        {
            sourcePlayer.Pause();
            sourceIsPlaying = false;
            btnSourcePlay.Content = "Play";
            return;
        }

        sourcePlayer.Play();
        sourceIsPlaying = true;
        btnSourcePlay.Content = "Pause";
        sourceTimer?.Start();
    }

    void SourcePlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (sourcePlayer?.NaturalDuration.HasTimeSpan != true)
        {
            return;
        }

        var duration = sourcePlayer.NaturalDuration.TimeSpan;
        sourceSeek.Maximum = Math.Max(0.1, duration.TotalSeconds);
        UpdateSourceTimeLabel();
        if (keepPlan is not null && editedVideoPath is null && currentPage == AppPage.Video)
        {
            DrawDropTrack();
        }
    }

    void SourcePlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        sourceIsPlaying = false;
        btnSourcePlay.Content = "Play";
        sourcePlayer.Stop();
        sourceSeek.Value = 0;
        UpdateSourceTimeLabel();
    }

    void SourceSeek_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        sourceSeekDragging = true;
    }

    void SourceSeek_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!sourceSeekDragging)
        {
            return;
        }

        sourceSeekDragging = false;
        SeekSource(sourceSeek.Value);
    }

    void SourceSeek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!sourceSeekDragging)
        {
            return;
        }

        UpdateSourceTimeLabel(TimeSpan.FromSeconds(sourceSeek.Value));
    }

    void SeekSource(double seconds)
    {
        if (sourcePlayer?.Source is null)
        {
            return;
        }

        if (seconds < 0)
        {
            seconds = 0;
        }

        sourcePlayer.Position = TimeSpan.FromSeconds(seconds);
        UpdateSourceTimeLabel();
    }

    void UpdateSourcePlayback()
    {
        if (sourceSeekDragging || sourcePlayer?.Source is null)
        {
            return;
        }

        if (sourceIsPlaying)
        {
            sourceSeek.Value = sourcePlayer.Position.TotalSeconds;
        }

        UpdateSourceTimeLabel();
    }

    void UpdateSourceTimeLabel(TimeSpan? position = null)
    {
        if (sourcePlayer is null || txtSourceTime is null)
        {
            return;
        }

        var current = position ?? sourcePlayer.Position;
        var duration = sourcePlayer.NaturalDuration.HasTimeSpan
            ? sourcePlayer.NaturalDuration.TimeSpan
            : TimeSpan.Zero;
        txtSourceTime.Text = SceneKeepPlanner.Clock(current) + " / " + SceneKeepPlanner.Clock(duration);
    }

    void StopSourcePlayer()
    {
        sourceIsPlaying = false;
        sourceSeekDragging = false;
        sourceTimer?.Stop();
        loadedSourcePath = null;
        if (sourcePlayer is not null)
        {
            try
            {
                sourcePlayer.Stop();
                sourcePlayer.Source = null;
            }
            catch (InvalidOperationException)
            {
            }
        }

        if (btnSourcePlay is not null)
        {
            btnSourcePlay.Content = "Play";
        }

        if (txtSourceTime is not null)
        {
            txtSourceTime.Text = "00:00:00 / 00:00:00";
        }

        if (sourceSeek is not null)
        {
            sourceSeek.Value = 0;
            sourceSeek.Maximum = 1;
        }
    }

    void ShowKeepPlan(
        SceneKeepPlan plan,
        string planPath,
        string playbackPath,
        IReadOnlyList<string?> covers,
        bool edited)
    {
        loadingDocument = true;
        StopPreviewPlayer();
        previewKeeps = edited ? [] : plan.Keeps;
        previewContent.Children.Clear();
        previewContent.Children.Add(new TextBlock
        {
            Text = edited ? "Edited clip" : "Keep clip plan",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.Black,
            Margin = new Thickness(0, 0, 0, 12)
        });
        previewContent.Children.Add(new TextBlock
        {
            Text = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "Target {0:0}% ±{1:0}%  ·  Actual {2:0.0}%  ·  {3:0.0}s / {4:0.0}s\n{5}\n{6}",
                plan.TargetRatio * 100,
                plan.Tolerance * 100,
                plan.ActualRatio * 100,
                plan.KeepSeconds,
                plan.DurationSeconds,
                playbackPath,
                planPath),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
            Margin = new Thickness(0, 0, 0, 18)
        });

        previewContent.Children.Add(BuildKeepPlayer(playbackPath, plan, edited));

        if (plan.Keeps.Count > 0)
        {
            previewContent.Children.Add(new TextBlock
            {
                Text = edited ? "Source keep ranges (original timeline)" : "Keep ranges",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.Black,
                Margin = new Thickness(0, 18, 0, 10)
            });
            foreach (var range in plan.Keeps)
            {
                previewContent.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0xEC, 0xFD, 0xF5)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 0, 8),
                    Child = new TextBlock
                    {
                        Text = SceneKeepPlanner.Clock(range.Start) + " - " + SceneKeepPlanner.Clock(range.End)
                            + "  (" + range.Seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "s)",
                        FontSize = 14,
                        Foreground = Brushes.Black
                    }
                });
            }
        }

        previewContent.Children.Add(new TextBlock
        {
            Text = "Scenes",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.Black,
            Margin = new Thickness(0, 18, 0, 10)
        });
        for (var index = 0; index < plan.Scenes.Count; index++)
        {
            var scene = plan.Scenes[index];
            var transcript = string.Join(" ", scene.Scene.Lines.Select(line => line.Text)).Trim();
            if (transcript.Length == 0)
            {
                transcript = "(no speech)";
            }

            var stack = new StackPanel();
            var coverPath = index < covers.Count ? covers[index] : null;
            var frame = LoadImageFile(coverPath);
            if (frame is not null)
            {
                stack.Children.Add(new Image
                {
                    Source = frame,
                    Stretch = Stretch.Uniform,
                    MaxHeight = 220,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 0, 0, 12)
                });
            }

            stack.Children.Add(new TextBlock
            {
                Text = (scene.Keep ? "KEEP" : "DROP")
                    + "  score " + scene.Score
                    + "   " + SceneKeepPlanner.Clock(scene.Scene.Start)
                    + " - " + SceneKeepPlanner.Clock(scene.Scene.End)
                    + "\n" + scene.Reason
                    + "\n" + transcript,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Malgun Gothic"),
                FontSize = 15,
                Foreground = Brushes.Black
            });

            previewContent.Children.Add(new Border
            {
                Background = new SolidColorBrush(scene.Keep
                    ? Color.FromRgb(0xEC, 0xFD, 0xF5)
                    : Color.FromRgb(0xF8, 0xFA, 0xFC)),
                BorderBrush = new SolidColorBrush(scene.Keep
                    ? Color.FromRgb(0x86, 0xEF, 0xAC)
                    : Color.FromRgb(0xE5, 0xE7, 0xEB)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(18),
                Margin = new Thickness(0, 0, 0, 14),
                Child = stack
            });
        }

        SetPlaceholderVisible(false);
        previewScroll.Visibility = Visibility.Visible;
        previewScroll.ScrollToTop();
        loadingDocument = false;
    }

    UIElement BuildKeepPlayer(string videoPath, SceneKeepPlan plan, bool edited)
    {
        var player = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Close,
            Stretch = Stretch.Uniform,
            Height = 348,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ScrubbingEnabled = true,
            Source = new Uri(videoPath)
        };
        previewPlayer = player;
        player.MediaOpened += (_, _) => UpdatePreviewTime();
        player.MediaEnded += (_, _) =>
        {
            previewPlayingKeeps = false;
            previewIsPlaying = false;
            UpdatePreviewTime();
        };

        var initialDuration = edited
            ? TimeSpan.FromSeconds(plan.KeepSeconds)
            : TimeSpan.FromSeconds(plan.DurationSeconds);
        previewTimeLabel = new TextBlock
        {
            Text = "00:00:00 / " + SceneKeepPlanner.Clock(initialDuration),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
            Margin = new Thickness(12, 0, 0, 0)
        };

        var playPause = new Button
        {
            Content = "Play / Pause",
            Height = 34,
            Padding = new Thickness(14, 0, 14, 0),
            FontSize = 13
        };
        playPause.Click += (_, _) => TogglePreviewPlayback();

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0)
        };
        if (!edited)
        {
            var playKeeps = new Button
            {
                Content = "Play Keeps",
                Height = 34,
                Margin = new Thickness(0, 0, 8, 0),
                Padding = new Thickness(14, 0, 14, 0),
                FontSize = 13,
                IsEnabled = plan.Keeps.Count > 0
            };
            playKeeps.Click += (_, _) => PlayKeepRanges();
            controls.Children.Add(playKeeps);
        }

        controls.Children.Add(playPause);
        controls.Children.Add(previewTimeLabel);

        previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        previewTimer.Tick += (_, _) =>
        {
            AdvanceKeepPlayback();
            UpdatePreviewTime();
        };
        previewTimer.Start();

        var stack = new StackPanel();
        stack.Children.Add(new Border
        {
            Background = Brushes.Black,
            CornerRadius = new CornerRadius(8),
            Child = player
        });
        stack.Children.Add(controls);
        stack.Children.Add(new TextBlock
        {
            Text = edited
                ? "This preview is the cut file: DROP ranges were removed and KEEP ranges were joined."
                : "Play Keeps skips DROP ranges on the original timeline.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
            Margin = new Thickness(0, 8, 0, 0)
        });
        return stack;
    }

    void PlayKeepRanges()
    {
        if (previewPlayer is null || previewKeeps.Count == 0)
        {
            return;
        }

        SeekPreview(previewKeeps[0].Start, play: true, keepMode: true);
    }

    void TogglePreviewPlayback()
    {
        if (previewPlayer is null)
        {
            return;
        }

        if (previewIsPlaying)
        {
            previewPlayer.Pause();
            previewIsPlaying = false;
            previewPlayingKeeps = false;
            return;
        }

        previewPlayingKeeps = false;
        previewPlayer.Play();
        previewIsPlaying = true;
    }

    void SeekPreview(TimeSpan time, bool play, bool keepMode)
    {
        if (previewPlayer is null)
        {
            return;
        }

        previewPlayingKeeps = keepMode;
        if (time < TimeSpan.Zero)
        {
            time = TimeSpan.Zero;
        }

        previewPlayer.Position = time;
        if (play)
        {
            previewPlayer.Play();
            previewIsPlaying = true;
        }

        UpdatePreviewTime();
    }

    void AdvanceKeepPlayback()
    {
        if (!previewPlayingKeeps || previewPlayer is null || previewKeeps.Count == 0)
        {
            return;
        }

        var position = previewPlayer.Position;
        foreach (var range in previewKeeps)
        {
            if (position >= range.Start && position < range.End)
            {
                return;
            }

            if (position < range.Start)
            {
                previewPlayer.Position = range.Start;
                previewPlayer.Play();
                previewIsPlaying = true;
                return;
            }
        }

        previewPlayingKeeps = false;
        previewIsPlaying = false;
        previewPlayer.Pause();
        previewPlayer.Position = previewKeeps[^1].End;
    }

    void UpdatePreviewTime()
    {
        if (previewTimeLabel is null || previewPlayer is null)
        {
            return;
        }

        var duration = previewPlayer.NaturalDuration.HasTimeSpan
            ? previewPlayer.NaturalDuration.TimeSpan
            : TimeSpan.Zero;
        previewTimeLabel.Text = SceneKeepPlanner.Clock(previewPlayer.Position)
            + " / "
            + SceneKeepPlanner.Clock(duration);
    }

    void StopPreviewPlayer()
    {
        previewPlayingKeeps = false;
        previewIsPlaying = false;
        if (previewTimer is not null)
        {
            previewTimer.Stop();
            previewTimer = null;
        }

        if (previewPlayer is not null)
        {
            try
            {
                previewPlayer.Stop();
                previewPlayer.Close();
            }
            catch (InvalidOperationException)
            {
            }

            previewPlayer = null;
        }

        previewTimeLabel = null;
        previewKeeps = [];
    }

    static BitmapImage? LoadImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.UriSource = new Uri(Path.GetFullPath(path));
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (IOException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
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
        var first = FirstParagraph(reportText);
        var covers = await ChooseCoversAsync(
            ffmpeg,
            videoPath,
            audioPath,
            mediaDirectory,
            string.IsNullOrWhiteSpace(first) ? [] : [first],
            log);
        return covers.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
    }

    static async Task<IReadOnlyList<string?>> ChooseCoversAsync(
        string ffmpeg,
        string videoPath,
        string audioPath,
        string mediaDirectory,
        IReadOnlyList<string> prompts,
        Action<string> log)
    {
        var paragraphs = prompts
            .Select(text => text.Trim())
            .Where(text => text.Length > 0)
            .ToList();
        if (paragraphs.Count == 0)
        {
            return [];
        }

        try
        {
            var sampleCount = Math.Clamp(Math.Max(8, paragraphs.Count * 2), 2, 24);
            var previews = await FfmpegExtractor.SamplePreviewsAsync(
                ffmpeg,
                videoPath,
                audioPath,
                mediaDirectory,
                sampleCount);
            var chosen = await ClipRanker.ChooseManyAsync(
                previews.Select(preview => preview.Path).ToList(),
                paragraphs,
                log,
                CancellationToken.None);
            var covers = new List<string?>();
            for (var index = 0; index < paragraphs.Count; index++)
            {
                var previewPath = index < chosen.Count ? chosen[index] : chosen.LastOrDefault();
                if (string.IsNullOrWhiteSpace(previewPath))
                {
                    covers.Add(null);
                    continue;
                }

                var match = previews.FirstOrDefault(preview => preview.Path == previewPath);
                log("Capturing cover " + (index + 1) + " of " + paragraphs.Count + "...");
                var cover = await FfmpegExtractor.CaptureCoverAsync(
                    ffmpeg,
                    videoPath,
                    match.Seconds,
                    mediaDirectory,
                    index);
                covers.Add(cover ?? previewPath);
            }

            return covers;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log("Could not choose frames (" + ex.Message + ").");
            return Enumerable.Repeat<string?>(null, paragraphs.Count).ToList();
        }
    }

    static async Task<IReadOnlyList<string?>> CaptureSceneCoversAsync(
        string ffmpeg,
        string videoPath,
        string mediaDirectory,
        IReadOnlyList<TranscriptScene> scenes,
        Action<string> log)
    {
        var sources = scenes.Select(scene => new SceneCoverSource(videoPath, scene)).ToList();
        return await CaptureSceneCoversAsync(ffmpeg, mediaDirectory, sources, log);
    }

    static async Task<IReadOnlyList<string?>> CaptureSceneCoversAsync(
        string ffmpeg,
        string mediaDirectory,
        IReadOnlyList<SceneCoverSource> sources,
        Action<string> log)
    {
        var covers = new List<string?>();
        for (var index = 0; index < sources.Count; index++)
        {
            log("Capturing cover " + (index + 1) + " of " + sources.Count + "...");
            try
            {
                var cover = await FfmpegExtractor.CaptureCoverAsync(
                    ffmpeg,
                    sources[index].VideoPath,
                    sources[index].Scene.MidSeconds,
                    mediaDirectory,
                    index);
                covers.Add(cover);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log("Could not capture frame " + (index + 1) + " (" + ex.Message + ").");
                covers.Add(null);
            }
        }

        return covers;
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

    DocxTemplate SelectedTemplate()
    {
        var label = (cboTemplate.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";
        return label.Contains("2", StringComparison.Ordinal)
            ? DocxTemplate.Card
            : DocxTemplate.Article;
    }

    string SelectedTextLanguage()
        => (cboLanguage.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "English";

    string SelectedVideoLanguage()
        => (cboVideoLanguage.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "English";

    void Template_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!uiReady || imgTemplatePreview is null || txtTemplatePreviewHint is null)
        {
            return;
        }

        if (SelectedTemplate() == DocxTemplate.Card)
        {
            imgTemplatePreview.Source = LoadPackImage("Assets/template2-card.jpg");
            txtTemplatePreviewHint.Text = "Card · image | title + body";
        }
        else
        {
            imgTemplatePreview.Source = LoadPackImage("Assets/template1-article.jpg");
            txtTemplatePreviewHint.Text = "Article · title → image → body";
        }
    }

    static ImageSource LoadPackImage(string relativePath)
    {
        var uri = new Uri("pack://application:,,,/" + relativePath.Replace('\\', '/'), UriKind.Absolute);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = uri;
        image.EndInit();
        image.Freeze();
        return image;
    }

    void ClearDocumentPreview(string placeholder = "Creating text...")
    {
        HideRewrite();
        StopPreviewPlayer();
        reportPath = null;
        previewContent.Children.Clear();
        previewScroll.Visibility = Visibility.Collapsed;
        videoPanel.Visibility = Visibility.Collapsed;
        SetPlaceholderVisible(true);
        txtPlaceholder.Text = placeholder;
        ShowStatus(placeholder);
    }

    void ShowScenes(IReadOnlyList<SceneCue> scenes, string videoPath, string assPath)
    {
        loadingDocument = true;
        previewContent.Children.Clear();
        previewContent.Children.Add(new TextBlock
        {
            Text = "Scene subtitles",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.Black,
            Margin = new Thickness(0, 0, 0, 12)
        });
        previewContent.Children.Add(new TextBlock
        {
            Text = videoPath + "\n" + assPath,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
            Margin = new Thickness(0, 0, 0, 22)
        });
        foreach (var scene in scenes)
        {
            previewContent.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(24),
                Margin = new Thickness(0, 0, 0, 18),
                Child = new TextBlock
                {
                    Text = "Scene " + scene.Number + "   " + Clock(scene.Start) + " - " + Clock(scene.End) + "\n" + scene.Text,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = new FontFamily("Malgun Gothic"),
                    FontSize = 16,
                    Foreground = Brushes.Black
                }
            });
        }

        SetPlaceholderVisible(false);
        previewScroll.Visibility = Visibility.Visible;
        previewScroll.ScrollToTop();
        loadingDocument = false;
    }

    static string Clock(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
        {
            time = TimeSpan.Zero;
        }

        return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    }

    void ShowPresentation(string path)
    {
        loadingDocument = true;
        var slides = ReportPptx.Read(path);
        previewContent.Children.Clear();
        foreach (var slide in slides)
        {
            var stack = new StackPanel();
            if (slide.Image is { Length: > 0 })
            {
                stack.Children.Add(new Image
                {
                    Source = LoadImage(slide.Image),
                    MaxHeight = 240,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 16)
                });
            }

            if (slide.Text.Length > 0)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = slide.Text,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = new FontFamily("Malgun Gothic"),
                    FontSize = 18,
                    Foreground = Brushes.Black
                });
            }

            previewContent.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(24),
                Margin = new Thickness(0, 0, 0, 18),
                Child = stack
            });
        }

        SetPlaceholderVisible(false);
        previewScroll.Visibility = Visibility.Visible;
        previewScroll.ScrollToTop();
        loadingDocument = false;
    }

    void ShowDocument(string path, bool scrollToTop = true)
    {
        HideRewrite();
        loadingDocument = true;
        var view = ReportDocx.Read(path);
        previewContent.Children.Clear();
        if (view.Template == DocxTemplate.Card)
        {
            ShowCardPreview(view);
        }
        else
        {
            ShowArticlePreview(view);
        }

        videoPanel.Visibility = Visibility.Collapsed;
        confirmBar.Visibility = Visibility.Collapsed;
        SetPlaceholderVisible(false);
        previewScroll.Visibility = Visibility.Visible;
        if (scrollToTop)
        {
            previewScroll.ScrollToTop();
        }

        loadingDocument = false;
    }

    void ShowArticlePreview(DocxView view)
    {
        for (var index = 0; index < view.Blocks.Count; index++)
        {
            var block = view.Blocks[index];
            previewContent.Children.Add(TitleEditor(block.Title, new Thickness(0, 0, 0, 10), index));
            if (block.Image is { Length: > 0 })
            {
                previewContent.Children.Add(CoverImage(block.Image, 576, new Thickness(0, 0, 0, 16), index));
            }

            previewContent.Children.Add(BodyEditor(block.Text, new Thickness(0, 0, 0, 28), index));
        }
    }

    void ShowCardPreview(DocxView view)
    {
        var blocks = view.Blocks.Count > 0 ? view.Blocks : [new DocxBlock(null, "", "")];
        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (block.Image is { Length: > 0 })
            {
                var picture = CoverImage(block.Image, 220, new Thickness(0), index);
                picture.HorizontalAlignment = HorizontalAlignment.Center;
                picture.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(picture, 0);
                grid.Children.Add(picture);
            }

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(TitleEditor(block.Title, new Thickness(0, 0, 0, 8), index));
            textStack.Children.Add(BodyEditor(block.Text, new Thickness(0), index));
            Grid.SetColumn(textStack, 2);
            grid.Children.Add(textStack);
            previewContent.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16),
                Margin = new Thickness(0, 0, 0, 18),
                Child = grid
            });
        }
    }

    Image CoverImage(byte[] bytes, double maxWidth, Thickness margin, int slot)
    {
        var picture = new Image
        {
            Source = LoadImage(bytes),
            MaxWidth = maxWidth,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.Hand,
            ToolTip = "Double-click to choose another frame.",
            Margin = margin,
            Tag = slot
        };
        picture.MouseLeftButtonDown += Image_MouseLeftButtonDown;
        return picture;
    }

    TextBox TitleEditor(string title, Thickness margin, int section)
    {
        var display = string.IsNullOrWhiteSpace(title) ? "" : "• " + title.Trim().TrimStart('•', '·', ' ').Trim();
        var editor = SectionEditor(display, margin, section, isTitle: true, bold: true);
        editor.FontSize = 16;
        return editor;
    }

    TextBox BodyEditor(string body, Thickness margin, int section)
    {
        return SectionEditor(body, margin, section, isTitle: false, bold: false);
    }

    TextBox SectionEditor(string text, Thickness margin, int section, bool isTitle, bool bold)
    {
        var editor = new TextBox
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = false,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            FontFamily = new FontFamily("Malgun Gothic"),
            FontSize = 15,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = Brushes.Black,
            CaretBrush = Brushes.Black,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = margin,
            Tag = new SectionField(section, isTitle),
            SpellCheck = { IsEnabled = false },
            IsInactiveSelectionHighlightEnabled = true
        };
        editor.TextChanged += Paragraph_TextChanged;
        return editor;
    }

    readonly record struct SectionField(int Index, bool IsTitle);

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.A || Keyboard.Modifiers != ModifierKeys.Shift || rewriting)
        {
            return;
        }

        var editor = FindSelectedEditor() ?? RestoreRewriteEditor();
        if (editor is null || editor.SelectionLength == 0)
        {
            return;
        }

        e.Handled = true;
        OpenRewrite(editor);
    }

    void OpenRewrite(TextBox editor)
    {
        rewriteEditor = editor;
        rewriteStart = editor.SelectionStart;
        rewriteLength = editor.SelectionLength;
        rewriteSelected = editor.SelectedText;
        if (rewriteSelected.Length == 0)
        {
            return;
        }

        txtRewriteHint.Text = "Rewriting: " + Truncate(rewriteSelected);
        txtRewritePrompt.Text = "";
        txtRewritePrompt.IsEnabled = true;
        rewritePanel.Visibility = Visibility.Visible;
        txtRewritePrompt.Focus();
        KeepSelection(editor, rewriteStart, rewriteLength);
    }

    void HideRewrite(bool clearSelection = false)
    {
        var editor = rewriteEditor;
        rewritePanel.Visibility = Visibility.Collapsed;
        txtRewritePrompt.Text = "";
        rewriteEditor = null;
        rewriteSelected = "";
        rewriteStart = 0;
        rewriteLength = 0;
        if (clearSelection && editor is not null)
        {
            editor.SelectionLength = 0;
        }
    }

    void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (rewriting || rewriteEditor is null)
        {
            return;
        }

        if (e.OriginalSource is not DependencyObject source)
        {
            HideRewrite(clearSelection: true);
            return;
        }

        if (IsInside(rewritePanel, source))
        {
            return;
        }

        if (FindParagraphEditor(source) is not null)
        {
            HideRewrite(clearSelection: false);
            return;
        }

        HideRewrite(clearSelection: true);
    }

    TextBox? FindSelectedEditor()
    {
        return FindChildren<TextBox>(previewContent)
            .FirstOrDefault(box => box.Tag is SectionField && box.SelectionLength > 0);
    }

    TextBox? RestoreRewriteEditor()
    {
        if (rewriteEditor is null || rewriteLength <= 0)
        {
            return null;
        }

        KeepSelection(rewriteEditor, rewriteStart, rewriteLength);
        return rewriteEditor.SelectionLength > 0 ? rewriteEditor : null;
    }

    static TextBox? FindParagraphEditor(DependencyObject node)
    {
        for (var current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TextBox editor && editor.Tag is SectionField)
            {
                return editor;
            }
        }

        return null;
    }

    static void KeepSelection(TextBox editor, int start, int length)
    {
        if (start < 0 || length <= 0 || start + length > editor.Text.Length)
        {
            return;
        }

        editor.Select(start, length);
    }

    static bool IsInside(DependencyObject root, DependencyObject node)
    {
        for (var current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current == root)
            {
                return true;
            }
        }

        return false;
    }

    void RewritePrompt_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideRewrite();
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = RewriteSelectionAsync();
        }
    }

    async Task RewriteSelectionAsync()
    {
        var editor = rewriteEditor;
        var selected = rewriteSelected;
        var start = rewriteStart;
        var length = rewriteLength;
        var instruction = txtRewritePrompt.Text.Trim();
        if (editor is null || selected.Length == 0)
        {
            HideRewrite();
            return;
        }

        if (instruction.Length == 0)
        {
            txtRewriteHint.Text = "Type how to change the selected text.";
            return;
        }

        rewriting = true;
        txtRewritePrompt.IsEnabled = false;
        SetBusy(true);
        try
        {
            ShowStatus("Rewriting the selected text...");
            var replacement = await TextRewriter.RewriteAsync(
                editor.Text,
                selected,
                instruction,
                ShowStatus,
                CancellationToken.None);
            if (start < 0 || start + length > editor.Text.Length || editor.Text.Substring(start, length) != selected)
            {
                txtRewritePrompt.IsEnabled = true;
                txtRewritePrompt.Focus();
                ShowStatus("The selected text changed before it could be rewritten.");
                return;
            }

            editor.Select(start, length);
            editor.SelectedText = replacement;
            rewriteEditor = editor;
            rewriteSelected = replacement;
            rewriteStart = start;
            rewriteLength = replacement.Length;
            KeepSelection(editor, rewriteStart, rewriteLength);
            txtRewriteHint.Text = "Rewriting: " + Truncate(rewriteSelected);
            txtRewritePrompt.Text = "";
            txtRewritePrompt.IsEnabled = true;
            txtRewritePrompt.Focus();
            KeepSelection(editor, rewriteStart, rewriteLength);
            ShowStatus("Updated the selected text. Shift+A or Enter to rewrite again.");
        }
        catch (Exception ex)
        {
            txtRewritePrompt.IsEnabled = true;
            txtRewriteHint.Text = ex.Message;
            ShowStatus(ex.Message);
        }
        finally
        {
            rewriting = false;
            SetBusy(false);
        }
    }

    static string Truncate(string text)
    {
        var line = text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        return line.Length <= 80 ? line : line[..77] + "...";
    }

    void Paragraph_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (loadingDocument || reportPath is null)
        {
            return;
        }

        var fields = FindChildren<TextBox>(previewContent)
            .Where(box => box.Tag is SectionField)
            .Select(box => (Box: box, Field: (SectionField)box.Tag))
            .ToList();
        if (fields.Count == 0)
        {
            return;
        }

        var count = fields.Max(item => item.Field.Index) + 1;
        var sections = new ReportSection[count];
        for (var index = 0; index < count; index++)
        {
            sections[index] = new ReportSection("", "");
        }

        foreach (var item in fields)
        {
            var text = item.Box.Text.Trim();
            if (item.Field.IsTitle)
            {
                text = text.TrimStart('•', '·', ' ').Trim();
                sections[item.Field.Index] = sections[item.Field.Index] with { Title = text };
            }
            else
            {
                sections[item.Field.Index] = sections[item.Field.Index] with { Body = text };
            }
        }

        try
        {
            ReportDocx.ReplaceSections(reportPath, sections);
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
        var slot = sender is FrameworkElement element && element.Tag is int index ? index : 0;
        await ChangeImageAsync(slot);
    }

    async Task ChangeImageAsync(int slot)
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
                var cover = await FfmpegExtractor.CaptureCoverAsync(ffmpeg, sourceVideoPath, seconds, mediaDirectory, slot);
                if (cover is not null)
                {
                    imagePath = cover;
                }
            }
        }

        ReportDocx.ReplaceImage(reportPath, imagePath, slot);
        ShowDocument(reportPath, scrollToTop: false);
        ShowStatus("Updated the report image. " + reportPath);
    }

    static IEnumerable<T> FindChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match)
        {
            yield return match;
        }

        if (parent is Panel panel)
        {
            foreach (var child in panel.Children.OfType<DependencyObject>())
            {
                foreach (var found in FindChildren<T>(child))
                {
                    yield return found;
                }
            }

            yield break;
        }

        if (parent is Decorator decorator && decorator.Child is DependencyObject nested)
        {
            foreach (var found in FindChildren<T>(nested))
            {
                yield return found;
            }
        }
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