using SmartCut.Core.Asr;
using SmartCut.Core.Settings;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>What the main window asks for: one source and the choices on the page.</summary>
/// <param name="Tracks">Audio tracks numbered from 1; null means automatic.</param>
/// <param name="OutDirSetting">The output folder as typed (placeholders allowed); empty for 工作目录\导出\&lt;stem&gt;.</param>
public sealed record DesktopRequest(
    string Source,
    double KeepRatio,
    string Mode,
    IReadOnlyList<int>? Tracks,
    bool MixTracks,
    string OutDirSetting,
    bool ExportXml,
    bool BurnSubs = false);

public sealed record DesktopResult(string Video, string? Subtitles, string? Xml, string Report, double Minutes, string OutputDir);

/// <summary>
/// The desktop app's "开始剪辑": remember the choices in conf\settings.json (the same fields the
/// Python app uses), make sure FFmpeg is there, then run the C# rule pipeline. The index goes
/// to 工作目录\索引\&lt;stem&gt; (cards_ui.index_dir_for), so both apps share it.
/// </summary>
public static class DesktopJob
{
    public static AppSettings Remember(string home, DesktopRequest request)
    {
        AppSettings settings = AppSettings.Load(home);
        settings.KeepRatio = request.KeepRatio;
        settings.EditMode = request.Mode;
        settings.Tracks = request.Tracks;
        settings.MixTracks = request.MixTracks;
        settings["out_autocut"] = request.OutDirSetting.Trim();
        settings["burn_subs"] = request.BurnSubs ? "1" : "0";
        settings.Save();
        return settings;
    }

    public static string IndexDir(string workRoot, string source)
    {
        string stem = Path.GetFileNameWithoutExtension(source);
        return Path.Combine(workRoot, "索引", stem.Length > 0 ? stem : "素材");
    }

    public static CutOptions Options(string home, string workRoot, DesktopRequest request, AppSettings settings) => new()
    {
        Source = request.Source,
        Home = home,
        OutputDir = settings.ResolveOutDir("out_autocut", request.Source, workRoot),
        IndexDir = IndexDir(workRoot, request.Source),
        KeepRatio = request.KeepRatio,
        Mode = request.Mode,
        Tracks = request.Tracks?.Select(t => t - 1).ToList(),
        MixTracks = request.MixTracks,
        BurnSubs = request.BurnSubs,
    };

    /// <summary>
    /// Runs the whole job. <paramref name="progress"/> gets null while the length of the work
    /// is unknown (FFmpeg download aside, analysis and editing) and 0–1 while rendering.
    /// </summary>
    public static async Task<DesktopResult> RunAsync(
        string home,
        DesktopRequest request,
        Func<ISpeechRecognizer> recognizer,
        Action<string> log,
        Action<double?> progress,
        CancellationToken cancel)
    {
        if (!File.Exists(request.Source))
        {
            throw new FileNotFoundException("素材不存在", request.Source);
        }
        AppSettings settings = Remember(home, request);
        string workRoot = WorkFolders.Root(home);
        progress(null);
        string ffmpeg = await EnsureFfmpegAsync(home, log, progress, cancel).ConfigureAwait(false);
        CutOptions options = Options(home, workRoot, request, settings) with { Ffmpeg = ffmpeg };
        return await Task.Run(() =>
        {
            var pipeline = new CutPipeline(options, recognizer, log, p => progress(p), cancel);
            progress(null);
            EditOutcome edit = pipeline.Edit();
            cancel.ThrowIfCancellationRequested();
            string? xml = request.ExportXml ? pipeline.ExportXml(edit) : null;
            progress(0.0);
            RenderOutcome render = pipeline.Render(edit);
            progress(1.0);
            return new DesktopResult(render.Video, render.Subtitles, xml, render.Report, render.Minutes, pipeline.OutputDir);
        }, cancel).ConfigureAwait(false);
    }

    /// <summary>FFmpeg as the pipeline finds it; when there is none, the pinned build is downloaded into home\bin first.</summary>
    public static async Task<string> EnsureFfmpegAsync(string home, Action<string> log, Action<double?> progress, CancellationToken cancel)
    {
        try
        {
            return Ffmpeg.Find(home);
        }
        catch (FileNotFoundException)
        {
        }
        log("没有找到 FFmpeg，下载固定版本（约 200 MB）…");
        var bytes = new Progress<(long Done, long Total)>(p => progress(p.Total > 0 ? (double)p.Done / p.Total : null));
        if (!await FfmpegInstaller.InstallAsync(home, log, bytes, cancel: cancel).ConfigureAwait(false))
        {
            throw new IOException("FFmpeg 下载失败，请检查网络后重试，或把 ffmpeg.exe 放进 " + Path.Combine(home, "bin"));
        }
        return Ffmpeg.Find(home);
    }
}
