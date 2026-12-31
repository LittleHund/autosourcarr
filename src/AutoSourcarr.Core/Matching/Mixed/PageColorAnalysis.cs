using AutoSourcarr.Core.BloodCore;

namespace AutoSourcarr.Core.Matching.Mixed;

/// <summary>One decoded chapter page, already reduced to at most 256×256 for colour analysis (RGB, 3 bytes per pixel)
/// plus the original page size (its shape tells a long strip from a paged layout).</summary>
public sealed record PageRaster(int Width, int Height, byte[] Rgb, int SampleWidth, int SampleHeight);

/// <summary>What one page shows: colored pixel fraction, mean saturation, distinct hue families, and the page size.</summary>
public sealed record PageColorSample(double ColoredFraction, double MeanSaturation, int HueBins, int Width, int Height);

/// <summary>Reads a few interior pages of one source record's newest chapter (implemented by the source runtime owner:
/// chapter list → page list → <see cref="PageColorAnalysis.SampleIndexes"/> → fetch and decode each image, bounded).</summary>
public interface IPageImageSource
{
    Task<IReadOnlyList<PageRaster>> SamplePagesAsync(string sourceId, long mangaId, int pages, CancellationToken cancellationToken);
}

/// <summary>
/// Port of color_profile.py (_inspect_color, _classify_samples) on raw pixels; no image library is needed here. The
/// arithmetic is done by the Blood library (blood/autosourcarr_core/page_color.blood, blood/README.md); this class is
/// its public face. Decoding the images stays in C#. A call the library does not answer throws
/// <see cref="MatchingCoreException"/>: there is then no colour profile, never a guessed one.
/// </summary>
public static class PageColorAnalysis
{
    /// <summary>A page at least this many times taller than wide is a vertical-scroll strip.</summary>
    public const double LongStripRatio = 2.5;
    private static readonly string[] Modes = ["unknown", "monochrome", "colored"];

    /// <summary>Nearly black/white pixels (text, gutters) are ignored; saturation and hue are Pillow's 0..255 HSV.</summary>
    public static PageColorSample Inspect(PageRaster page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var (coloredFraction, meanSaturation, hueBins) = BloodMatching.Inspect(page.Rgb);
        return new(coloredFraction, meanSaturation, hueBins, page.Width, page.Height);
    }

    /// <summary>Released page vote: ≥60% colored pages → colored, ≤20% → monochrome, otherwise unknown (0.45).</summary>
    public static (string Mode, double Confidence, double ColoredFraction) Classify(IReadOnlyList<PageColorSample> samples, double coloredPixelFraction)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var (mode, confidence, fraction) = BloodMatching.Classify(samples, coloredPixelFraction);
        return (Modes[mode], confidence, fraction);
    }

    /// <summary>True when most sampled pages are tall vertical strips.</summary>
    public static bool LongStrip(IReadOnlyList<PageColorSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        return BloodMatching.LongStrip(samples);
    }

    /// <summary>Interior page indexes (cover, title and end cards avoided), as released.</summary>
    public static IReadOnlyList<int> SampleIndexes(int count, int sampleCount) => BloodMatching.SampleIndexes(count, sampleCount);
}
