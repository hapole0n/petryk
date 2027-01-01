using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Petryk.Audio;
using Petryk.Infrastructure;
using Petryk.Rendering;
using Petryk.Speech;
using Petryk.Taskbar;
using Petryk.UI;
using Petryk.Usage;

// petryk-film timeline <wav> [--models DIR] [--seed N]   what the widget does while it hears this file, as JSON
// petryk-film hare <width> <height>                      every frame of the atlas on an empty widget, raw RGBA on stdout
// petryk-film states                                     the texts of every demo state, as JSON
// petryk-film place <full width> <compact width>         where the widget goes while the icons on a taskbar become more
//
// Nothing is drawn by a second program: the hare comes from SpriteAtlas and PixelBlit, its movements from HareAnimator, the
// finger from FingerController, the words from SpeechPipeline, the place from TaskbarGeometry and Placement.

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
return args switch
{
    ["timeline", var wav, ..] => Timeline(wav, Option("--models"), int.Parse(Option("--seed") ?? "7")),
    ["hare", var w, var h] => Hare(int.Parse(w), int.Parse(h)),
    ["states"] => States(),
    ["place", var full, var compact] => Place(int.Parse(full), int.Parse(compact)),
    _ => Usage(),
};

string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;

static int Usage()
{
    Console.Error.WriteLine("usage: petryk-film timeline <wav> [--models DIR] [--seed N] | hare <width> <height> | states | place <full> <compact>");
    return 2;
}

static int Timeline(string path, string? modelsDir, int seed)
{
    var settings = new AppSettings { VoskModel = SpeechModelPaths.NoVosk };
    if (SpeechModelPaths.Locate(settings, modelsDir ?? AppPaths.ModelsDir, out var problem) is not { } models)
    {
        Console.Error.WriteLine($"{problem}\nRun tools/get-models.sh first, or name the folder with --models.");
        return 1;
    }
    var clock = new FilmClock();
    using var pipeline = new SpeechPipeline(models, settings.KwsSensitivity, clock, startThread: false);
    var finger = new FingerController(clock, () => new FingerOptions(TimeSpan.FromSeconds(settings.FingerHoldSeconds),
        TimeSpan.FromSeconds(settings.FingerMaxSeconds), TimeSpan.FromSeconds(settings.FingerCooldownSeconds)));
    var hare = new HareAnimator(SpriteAtlas.LoadEmbedded(), clock, new Random(seed));
    var (words, speech, up, frames) = (new List<object>(), new List<object>(), new List<object>(), new List<object>());
    double Now() => Math.Round((clock.Now - DateTimeOffset.UnixEpoch).TotalSeconds, 3);
    pipeline.WordDetected += e =>
    {
        words.Add(new { t = Now(), word = e.Keyword, src = e.Source });
        finger.OnWord();
    };
    pipeline.SpeechChanged += on =>
    {
        speech.Add(new { t = Now(), on });
        finger.OnSpeech(on);
    };
    finger.FingerChanged += on =>
    {
        up.Add(new { t = Now(), on });
        hare.SetFinger(on);
    };

    pipeline.BeginStream();
    using var wav = new WavFile(path);
    var block = new float[SpeechPipeline.Block];
    var shown = "";
    for (int n; (n = wav.Read(block)) > 0;)
    {
        clock.Now += TimeSpan.FromSeconds((double)n / SpeechPipeline.SampleRate);
        pipeline.ProcessDirect(block, n);
        finger.Tick();
        hare.Tick();
        if (hare.CurrentFrame != shown)
            frames.Add(new { t = Now(), frame = shown = hare.CurrentFrame, animation = hare.CurrentAnimation });
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        file = Path.GetFileName(path), seconds = Now(), sensitivity = settings.KwsSensitivity,
        threshold = SpeechPipeline.ThresholdFor(settings.KwsSensitivity), seed, words, speech, finger = up, frames,
    }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}

// One picture after another, width x height x 4 bytes, straight alpha, in the order of the names on stderr.
static int Hare(int width, int height)
{
    var atlas = SpriteAtlas.LoadEmbedded();
    var scale = PixelBlit.SpriteScale(height);
    using var output = Console.OpenStandardOutput();
    foreach (var name in atlas.FrameNames)
    {
        var pixels = new uint[width * height];
        PixelBlit.BlitScaled(atlas.Pixels(name), atlas.FrameWidth, atlas.FrameHeight, scale, pixels, width, height, 0,
            (height - atlas.FrameHeight * scale) / 2);
        for (var i = 0; i < pixels.Length; i++) // the sprites are opaque or empty, so premultiplied equals straight; BGRA to RGBA
            pixels[i] = (pixels[i] & 0xFF00FF00) | (pixels[i] & 0xFF) << 16 | (pixels[i] >> 16 & 0xFF);
        output.Write(MemoryMarshal.AsBytes(pixels.AsSpan()));
        Console.Error.WriteLine(name);
    }
    return 0;
}

static int States()
{
    var now = new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero);
    var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");
    object? Row(WindowView? w) => w is null ? null : new { w.Label, left = UsageFormatter.Percent(w), reset = UsageFormatter.ResetShort(w, zone), severity = w.Severity.ToString() };
    Console.WriteLine(JsonSerializer.Serialize(DemoDriver.States(now, zone).Select(s => new { s.Name, stale = s.View.IsStale, five = Row(s.View.FiveHour), seven = Row(s.View.SevenDay) }),
        new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    return 0;
}

// A taskbar of 1920 x 60 pixels at 125 %: more and more centred icons, then the Widgets button (weather) appears on the left.
static int Place(int full, int compact)
{
    const int Icon = 55, Weather = 190;
    var tray = new Rectangle(0, 1020, 1920, 60);
    var stable = new StabilityFilter<TaskbarLayout>();
    var steps = new List<object>();
    foreach (var (icons, widgets) in Enumerable.Range(4, 21).Select(n => (n, false)).Concat(Enumerable.Range(0, 21).Select(n => (24 - n, true))))
    {
        var start = (tray.Width - icons * Icon) / 2;
        List<UiaElementInfo> elements = [new("TaskbarFrame", "Taskbar.TaskbarFrameAutomationPeer", tray, false, 1),
            .. Enumerable.Range(0, icons).Select(i => new UiaElementInfo(i == 0 ? "StartButton" : "", "", new Rectangle(start + i * Icon, tray.Top, Icon, tray.Height), false, 1))];
        if (widgets)
            elements.Add(new("WidgetsButton", "", new Rectangle(8, tray.Top, Weather, tray.Height), false, 1));
        var left = TaskbarGeometry.FindLeftObstacle(elements, tray, start, ownProcessId: 2) is var i and >= 0 ? elements[i].Rect.Right : (int?)null;
        var offered = TaskbarGeometry.Compose(1, tray, 120, start, elements[1].Rect, left, "uia:StartButton");
        for (var pass = 1; pass <= 2; pass++) // a layout counts after two equal passes
        {
            stable.Offer(offered);
            if (stable.Applied is not { } at)
                continue;
            var fit = Placement.Decide(at.GapRect.Width, full, compact);
            var where = fit == PlacementFit.Hidden ? null
                : Placement.Place(at.GapRect, at.BandTop, at.BandBottom, fit == PlacementFit.Full ? full : compact, tray.Height, alignLeft: !at.WidgetsButtonFound);
            steps.Add(new { icons, widgets, start, pass, gap = new[] { at.GapRect.Left, at.GapRect.Right }, fit = fit.ToString(), x = where?.Left, width = where?.Width });
        }
    }
    Console.WriteLine(JsonSerializer.Serialize(new { tray = tray.Width, weather = Weather, icon = Icon, margin = Placement.Margin, full, compact, steps }));
    return 0;
}

/// <summary>The position in the file as wall clock and monotonic clock.</summary>
internal sealed class FilmClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => Now;
    public override long GetTimestamp() => Now.UtcTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}
