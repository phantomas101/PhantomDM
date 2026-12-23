using System.Globalization;
using System.Xml.Linq;

namespace PhantomDM.Media;

public sealed record DashTimelineEntry(long StartTime, long Duration, long Repeat);

public sealed record DashSegmentTemplate(
    string? Initialization,
    string? Media,
    long Timescale,
    long? Duration,
    long StartNumber,
    long PresentationTimeOffset,
    IReadOnlyList<DashTimelineEntry> Timeline);

public sealed record DashSegmentList(
    Uri? InitializationUrl,
    IReadOnlyList<Uri> SegmentUrls);

public sealed record DashSegmentBase(
    string? InitializationRange,
    string? IndexRange);

public sealed record DashRepresentation(
    string Id,
    long Bandwidth,
    int? Width,
    int? Height,
    string? Codecs,
    string? MimeType,
    double? FrameRate,
    string? AudioSamplingRate,
    Uri? BaseUrl,
    DashSegmentTemplate? SegmentTemplate,
    DashSegmentList? SegmentList,
    DashSegmentBase? SegmentBase)
{
    public string Describe() =>
        (Width is not null && Height is not null ? $"{Width}x{Height} " : "") +
        $"{Bandwidth / 1000} kbps" +
        (string.IsNullOrEmpty(Codecs) ? "" : $" ({Codecs})");
}

public sealed record DashAdaptationSet(
    string? Id,
    string? MimeType,
    string? ContentType,
    string? Codecs,
    string? Language,
    Uri? BaseUrl,
    DashSegmentTemplate? SegmentTemplate,
    DashSegmentList? SegmentList,
    DashSegmentBase? SegmentBase,
    IReadOnlyList<DashRepresentation> Representations)
{
    /// <summary>"video", "audio", "text" (subtitles) or the raw content type.</summary>
    public string Kind
    {
        get
        {
            var probe = (ContentType ?? MimeType ?? Representations.FirstOrDefault()?.MimeType ?? string.Empty)
                .ToLowerInvariant();
            if (probe.StartsWith("video", StringComparison.Ordinal)) return "video";
            if (probe.StartsWith("audio", StringComparison.Ordinal)) return "audio";
            if (probe.StartsWith("text", StringComparison.Ordinal) ||
                probe.Contains("vtt") || probe.Contains("ttml")) return "text";
            return probe;
        }
    }
}

public sealed record DashPeriod(
    string? Id,
    TimeSpan? Duration,
    Uri? BaseUrl,
    IReadOnlyList<DashAdaptationSet> AdaptationSets);

public sealed record DashManifest(
    Uri SourceUrl,
    bool IsDynamic,
    TimeSpan? MediaPresentationDuration,
    DateTimeOffset? AvailabilityStartTime,
    TimeSpan? TimeShiftBufferDepth,
    TimeSpan? SuggestedPresentationDelay,
    Uri? BaseUrl,
    IReadOnlyList<DashPeriod> Periods,
    string? ContentProtectionSchemeId)
{
    public bool IsDrmProtected => ContentProtectionSchemeId is not null;
}

/// <summary>
/// MPEG-DASH MPD parsing (basics PhantomDM downloads): static and dynamic
/// manifests, Periods, AdaptationSets, Representations, SegmentTemplate
/// (including $Number$/$Time$/$RepresentationID$/$Bandwidth$ and segment
/// timelines), SegmentList, SegmentBase, and relative BaseURL resolution.
/// ContentProtection is reported so the downloader can refuse DRM streams.
/// </summary>
public static class DashManifestParser
{
    public static DashManifest Parse(string xml, Uri sourceUrl)
    {
        XDocument document;
        try
        {
            document = XDocument.Parse(xml);
        }
        catch (Exception ex)
        {
            throw new MediaManifestException($"The response from {sourceUrl.Host} is not a valid DASH manifest: {ex.Message}");
        }

        var root = document.Root;
        if (root is null || root.Name.LocalName != "MPD")
        {
            throw new MediaManifestException($"The response from {sourceUrl.Host} is not a DASH manifest (missing MPD root).");
        }

        var protection = Descendants(root, "ContentProtection").FirstOrDefault();
        var schemeId = protection is null
            ? null
            : Attr(protection, "schemeIdUri") ?? "present";

        var mpdBase = ResolveBase(sourceUrl, ChildText(root, "BaseURL"));
        var periods = Children(root, "Period")
            .Select(p => ParsePeriod(p, mpdBase))
            .ToList();
        if (periods.Count == 0)
        {
            throw new MediaManifestException("The DASH manifest contains no Periods.");
        }

        return new DashManifest(
            sourceUrl,
            string.Equals(Attr(root, "type"), "dynamic", StringComparison.OrdinalIgnoreCase),
            ParseDuration(Attr(root, "mediaPresentationDuration")),
            ParseDateTime(Attr(root, "availabilityStartTime")),
            ParseDuration(Attr(root, "timeShiftBufferDepth")),
            ParseDuration(Attr(root, "suggestedPresentationDelay")),
            mpdBase,
            periods,
            schemeId);
    }

    /// <summary>
    /// Builds the ordered segment plan for one representation: init segment
    /// first (when the template/list/base declares one), then media segments.
    /// </summary>
    public static IReadOnlyList<MediaSegmentPlan> BuildSegmentPlan(
        DashManifest manifest, DashPeriod period, DashAdaptationSet adaptation, DashRepresentation representation)
    {
        var baseUrl = representation.BaseUrl ?? adaptation.BaseUrl ?? period.BaseUrl ?? manifest.BaseUrl ?? manifest.SourceUrl;
        var template = representation.SegmentTemplate ?? adaptation.SegmentTemplate;
        var list = representation.SegmentList ?? adaptation.SegmentList;
        var segmentBase = representation.SegmentBase ?? adaptation.SegmentBase;
        var periodDuration = period.Duration ?? manifest.MediaPresentationDuration;

        var segments = new List<MediaSegmentPlan>();

        if (template is not null)
        {
            if (!string.IsNullOrEmpty(template.Initialization))
            {
                segments.Add(new MediaSegmentPlan(0,
                    new Uri(baseUrl, ExpandTemplate(template.Initialization, representation, template.StartNumber, 0))));
            }

            if (string.IsNullOrEmpty(template.Media))
            {
                throw new MediaManifestException("SegmentTemplate has no media attribute.");
            }

            var timescale = template.Timescale > 0 ? template.Timescale : 1;
            if (template.Timeline.Count > 0)
            {
                long time = template.PresentationTimeOffset;
                var number = template.StartNumber;
                foreach (var entry in template.Timeline)
                {
                    if (entry.StartTime >= 0)
                    {
                        time = entry.StartTime;
                    }

                    var repeats = entry.Repeat;
                    if (repeats < 0)
                    {
                        // Repeat until period end (or a sane cap for dynamic).
                        if (periodDuration is null)
                        {
                            throw new MediaManifestException(
                                "Segment timeline repeats indefinitely without a period duration; cannot plan segments.");
                        }

                        var endTicks = (long)(periodDuration.Value.TotalSeconds * timescale);
                        repeats = Math.Max(0, (endTicks - time + entry.Duration - 1) / entry.Duration - 1);
                    }

                    for (long r = 0; r <= repeats; r++)
                    {
                        segments.Add(new MediaSegmentPlan(
                            segments.Count,
                            new Uri(baseUrl, ExpandTemplate(template.Media, representation, number, time)),
                            DurationSeconds: (double)entry.Duration / timescale));
                        time += entry.Duration;
                        number++;
                    }
                }
            }
            else if (template.Duration is { } duration && duration > 0)
            {
                var segmentSeconds = (double)duration / timescale;
                long count;
                var firstNumber = template.StartNumber;
                if (!manifest.IsDynamic)
                {
                    if (periodDuration is null)
                    {
                        throw new MediaManifestException(
                            "Static DASH manifest without a duration; cannot plan SegmentTemplate segments.");
                    }

                    count = (long)Math.Ceiling(periodDuration.Value.TotalSeconds / segmentSeconds);
                }
                else
                {
                    // Dynamic basics: segments available from
                    // availabilityStartTime up to now (minus presentation
                    // delay), clipped to the time-shift window.
                    if (manifest.AvailabilityStartTime is null)
                    {
                        throw new MediaManifestException(
                            "Dynamic DASH manifest without availabilityStartTime or a segment timeline is not supported.");
                    }

                    var availableUntil = DateTimeOffset.UtcNow -
                                         (manifest.SuggestedPresentationDelay ?? TimeSpan.Zero);
                    var elapsed = (availableUntil - manifest.AvailabilityStartTime.Value).TotalSeconds;
                    if (elapsed <= 0)
                    {
                        throw new MediaManifestException("Dynamic DASH stream has no segments available yet.");
                    }

                    var total = (long)Math.Floor(elapsed / segmentSeconds);
                    var windowStart = manifest.TimeShiftBufferDepth is { } depth
                        ? Math.Max(0, total - (long)Math.Floor(depth.TotalSeconds / segmentSeconds))
                        : 0;
                    firstNumber = template.StartNumber + windowStart;
                    count = total - windowStart;
                }

                for (long i = 0; i < count; i++)
                {
                    var number = firstNumber + i;
                    var time = template.PresentationTimeOffset + (number - template.StartNumber) * duration;
                    segments.Add(new MediaSegmentPlan(
                        segments.Count,
                        new Uri(baseUrl, ExpandTemplate(template.Media, representation, number, time)),
                        DurationSeconds: segmentSeconds));
                }
            }
            else
            {
                throw new MediaManifestException("SegmentTemplate has neither duration nor a segment timeline.");
            }
        }
        else if (list is not null)
        {
            if (list.InitializationUrl is not null)
            {
                segments.Add(new MediaSegmentPlan(0, list.InitializationUrl));
            }

            foreach (var url in list.SegmentUrls)
            {
                segments.Add(new MediaSegmentPlan(segments.Count, url));
            }
        }
        else if (segmentBase is not null)
        {
            // Single-file representation: the BaseURL is the media file. With
            // an initialization range, fetch init bytes then the remainder as
            // two range segments of the same file.
            var fileUrl = representation.BaseUrl ?? adaptation.BaseUrl ?? period.BaseUrl ?? manifest.SourceUrl;
            var initRange = ParseRange(segmentBase.InitializationRange);
            if (initRange is { } range)
            {
                segments.Add(new MediaSegmentPlan(0, fileUrl, range.From, range.To));
                segments.Add(new MediaSegmentPlan(1, fileUrl, range.To + 1, null));
            }
            else
            {
                segments.Add(new MediaSegmentPlan(0, fileUrl));
            }
        }
        else if (representation.BaseUrl is not null)
        {
            segments.Add(new MediaSegmentPlan(0, representation.BaseUrl));
        }
        else
        {
            throw new MediaManifestException(
                $"Representation {representation.Id} has no SegmentTemplate, SegmentList, or SegmentBase.");
        }

        if (segments.Count == 0)
        {
            throw new MediaManifestException("The DASH manifest produced no segments for the selected representation.");
        }

        return segments;
    }

    /// <summary>Expands $RepresentationID$/$Bandwidth$/$Number$/$Time$ (with %0Nd padding).</summary>
    public static string ExpandTemplate(string template, DashRepresentation representation, long number, long time)
    {
        var result = template
            .Replace("$$", "\u0001", StringComparison.Ordinal)
            .Replace("$RepresentationID$", representation.Id, StringComparison.Ordinal)
            .Replace("$Bandwidth$", representation.Bandwidth.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        result = ExpandNumbered(result, "$Number", number);
        result = ExpandNumbered(result, "$Time", time);
        return result.Replace("\u0001", "$", StringComparison.Ordinal);
    }

    private static string ExpandNumbered(string text, string token, long value)
    {
        var index = text.IndexOf(token, StringComparison.Ordinal);
        while (index >= 0)
        {
            var end = text.IndexOf('$', index + token.Length);
            if (end < 0)
            {
                break;
            }

            var format = text[(index + token.Length)..end]; // e.g. %05d or empty
            string replacement;
            if (format.StartsWith("%0", StringComparison.Ordinal) &&
                format.EndsWith('d') &&
                int.TryParse(format[2..^1], out var width))
            {
                replacement = value.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');
            }
            else
            {
                replacement = value.ToString(CultureInfo.InvariantCulture);
            }

            text = text[..index] + replacement + text[(end + 1)..];
            index = text.IndexOf(token, index + replacement.Length, StringComparison.Ordinal);
        }

        return text;
    }

    // ------------------------------------------------------------- parsing

    private static DashPeriod ParsePeriod(XElement element, Uri? parentBase)
    {
        var baseUrl = ResolveBase(parentBase, ChildText(element, "BaseURL"));
        var adaptations = Children(element, "AdaptationSet")
            .Select(a => ParseAdaptation(a, baseUrl))
            .ToList();
        return new DashPeriod(
            Attr(element, "id"),
            ParseDuration(Attr(element, "duration")),
            baseUrl,
            adaptations);
    }

    private static DashAdaptationSet ParseAdaptation(XElement element, Uri? parentBase)
    {
        var baseUrl = ResolveBase(parentBase, ChildText(element, "BaseURL"));
        var representations = Children(element, "Representation")
            .Select(r => ParseRepresentation(r, baseUrl))
            .ToList();
        return new DashAdaptationSet(
            Attr(element, "id"),
            Attr(element, "mimeType"),
            Attr(element, "contentType"),
            Attr(element, "codecs"),
            Attr(element, "lang"),
            baseUrl,
            ParseTemplate(Child(element, "SegmentTemplate")),
            ParseList(Child(element, "SegmentList"), baseUrl),
            ParseBase(Child(element, "SegmentBase")),
            representations);
    }

    private static DashRepresentation ParseRepresentation(XElement element, Uri? parentBase)
    {
        var baseUrl = ResolveBase(parentBase, ChildText(element, "BaseURL"));
        return new DashRepresentation(
            Attr(element, "id") ?? string.Empty,
            ParseLong(Attr(element, "bandwidth")) ?? 0,
            ParseInt(Attr(element, "width")),
            ParseInt(Attr(element, "height")),
            Attr(element, "codecs"),
            Attr(element, "mimeType"),
            ParseFrameRate(Attr(element, "frameRate")),
            Attr(element, "audioSamplingRate"),
            baseUrl,
            ParseTemplate(Child(element, "SegmentTemplate")),
            ParseList(Child(element, "SegmentList"), baseUrl),
            ParseBase(Child(element, "SegmentBase")));
    }

    private static DashSegmentTemplate? ParseTemplate(XElement? element)
    {
        if (element is null)
        {
            return null;
        }

        var timeline = new List<DashTimelineEntry>();
        var timelineElement = Child(element, "SegmentTimeline");
        if (timelineElement is not null)
        {
            foreach (var s in Children(timelineElement, "S"))
            {
                timeline.Add(new DashTimelineEntry(
                    ParseLong(Attr(s, "t")) ?? -1,
                    ParseLong(Attr(s, "d")) ?? 0,
                    ParseLong(Attr(s, "r")) ?? 0));
            }
        }

        return new DashSegmentTemplate(
            Attr(element, "initialization"),
            Attr(element, "media"),
            ParseLong(Attr(element, "timescale")) ?? 1,
            ParseLong(Attr(element, "duration")),
            ParseLong(Attr(element, "startNumber")) ?? 1,
            ParseLong(Attr(element, "presentationTimeOffset")) ?? 0,
            timeline);
    }

    private static DashSegmentList? ParseList(XElement? element, Uri? baseUrl)
    {
        if (element is null)
        {
            return null;
        }

        var initialization = Child(element, "Initialization");
        var initSource = initialization is null ? null : Attr(initialization, "sourceURL");
        var urls = Children(element, "SegmentURL")
            .Select(s => Attr(s, "media"))
            .Where(u => !string.IsNullOrEmpty(u))
            .Select(u => baseUrl is null ? new Uri(u!, UriKind.RelativeOrAbsolute) : new Uri(baseUrl, u!))
            .ToList();
        return new DashSegmentList(
            initSource is null || baseUrl is null ? null : new Uri(baseUrl, initSource),
            urls);
    }

    private static DashSegmentBase? ParseBase(XElement? element)
    {
        if (element is null)
        {
            return null;
        }

        var initialization = Child(element, "Initialization");
        return new DashSegmentBase(
            initialization is null ? null : Attr(initialization, "range"),
            Attr(element, "indexRange"));
    }

    private static (long From, long To)? ParseRange(string? range)
    {
        if (string.IsNullOrEmpty(range))
        {
            return null;
        }

        var parts = range.Split('-');
        if (parts.Length == 2 &&
            long.TryParse(parts[0], out var from) &&
            long.TryParse(parts[1], out var to))
        {
            return (from, to);
        }

        return null;
    }

    internal static Uri? ResolveBase(Uri? parent, string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return parent;
        }

        return parent is null
            ? new Uri(reference.Trim(), UriKind.RelativeOrAbsolute)
            : new Uri(parent, reference.Trim());
    }

    private static IEnumerable<XElement> Children(XElement parent, string localName) =>
        parent.Elements().Where(e => e.Name.LocalName == localName);

    private static XElement? Child(XElement parent, string localName) =>
        Children(parent, localName).FirstOrDefault();

    private static IEnumerable<XElement> Descendants(XElement parent, string localName) =>
        parent.Descendants().Where(e => e.Name.LocalName == localName);

    private static string? ChildText(XElement parent, string localName) =>
        Child(parent, localName)?.Value.Trim();

    private static string? Attr(XElement element, string name) =>
        element.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;

    private static long? ParseLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;

    private static int? ParseInt(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;

    private static double? ParseFrameRate(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var parts = value.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], CultureInfo.InvariantCulture, out var den) && den != 0)
        {
            return num / den;
        }

        return double.TryParse(value, CultureInfo.InvariantCulture, out var result) ? result : null;
    }

    private static DateTimeOffset? ParseDateTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var result)
            ? result
            : null;

    /// <summary>Parses ISO-8601 durations used by DASH (PT1H2M3.5S, P1DT2H).</summary>
    internal static TimeSpan? ParseDuration(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return System.Xml.XmlConvert.ToTimeSpan(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
