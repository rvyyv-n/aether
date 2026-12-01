using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;

namespace Aether.Server.LanHost;

internal static class WatchPage
{
    private const string ResourceName = "WatchPage.html";
    private const string HtmlTitlePlaceholder = "__AETHER_HTML_TITLE__";
    private const string JsTokenPlaceholder = "__AETHER_JS_TOKEN__";
    private const string JsMimePlaceholder = "__AETHER_JS_MIME__";
    private const string JsTitlePlaceholder = "__AETHER_JS_TITLE__";

    private enum Placeholder
    {
        HtmlTitle,
        JsToken,
        JsMime,
        JsTitle,
    }

    private readonly record struct TemplateSegment(string Prefix, Placeholder Slot);

    private static readonly (string Token, Placeholder Slot)[] Placeholders =
    [
        (HtmlTitlePlaceholder, Placeholder.HtmlTitle),
        (JsTokenPlaceholder, Placeholder.JsToken),
        (JsMimePlaceholder, Placeholder.JsMime),
        (JsTitlePlaceholder, Placeholder.JsTitle),
    ];

    private static readonly (TemplateSegment[] Segments, string Suffix, int BaseLength) CompiledTemplate = CompileTemplate();

    // Self-contained on purpose: the phone must not need anything beyond this server.
    // canPlayType only knows the container, so a codec the phone can't decode (HEVC in mp4) is caught
    // afterwards: an error event, or metadata that loads with no picture (videoWidth 0).
    public static string Build(string token, string mime) => Build(token, mime, "Aether");

    public static string Build(string token, string mime, string title)
    {
        string safeTitle = string.IsNullOrWhiteSpace(title) ? "Aether" : title;
        string htmlTitle = WebUtility.HtmlEncode(safeTitle);
        string jsTitle = JavaScriptEncoder.Default.Encode(safeTitle);
        string jsToken = JavaScriptEncoder.Default.Encode(token);
        string jsMime = JavaScriptEncoder.Default.Encode(mime);

        (TemplateSegment[] segments, string suffix, int baseLength) = CompiledTemplate;
        var sb = new StringBuilder(baseLength + htmlTitle.Length * 2 + jsTitle.Length + jsToken.Length + jsMime.Length);
        foreach (TemplateSegment segment in segments)
        {
            sb.Append(segment.Prefix);
            sb.Append(segment.Slot switch
            {
                Placeholder.HtmlTitle => htmlTitle,
                Placeholder.JsToken => jsToken,
                Placeholder.JsMime => jsMime,
                Placeholder.JsTitle => jsTitle,
                _ => string.Empty,
            });
        }
        sb.Append(suffix);
        return sb.ToString();
    }

    private static (TemplateSegment[] Segments, string Suffix, int BaseLength) CompileTemplate()
    {
        using Stream stream = typeof(WatchPage).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' was not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string raw = reader.ReadToEnd();

        var segments = new List<TemplateSegment>(6);
        int cursor = 0;
        int baseLength = 0;
        bool sawHtmlTitle = false, sawJsToken = false, sawJsMime = false, sawJsTitle = false;

        while (true)
        {
            int nextIndex = -1;
            int matchedLength = 0;
            Placeholder matchedSlot = default;

            foreach ((string marker, Placeholder slot) in Placeholders)
            {
                int idx = raw.IndexOf(marker, cursor, StringComparison.Ordinal);
                if (idx >= 0 && (nextIndex < 0 || idx < nextIndex))
                {
                    nextIndex = idx;
                    matchedLength = marker.Length;
                    matchedSlot = slot;
                }
            }

            if (nextIndex < 0)
            {
                break;
            }

            string prefix = raw[cursor..nextIndex];
            segments.Add(new TemplateSegment(prefix, matchedSlot));
            baseLength += prefix.Length;
            cursor = nextIndex + matchedLength;

            switch (matchedSlot)
            {
                case Placeholder.HtmlTitle: sawHtmlTitle = true; break;
                case Placeholder.JsToken: sawJsToken = true; break;
                case Placeholder.JsMime: sawJsMime = true; break;
                case Placeholder.JsTitle: sawJsTitle = true; break;
            }
        }

        if (!sawHtmlTitle || !sawJsToken || !sawJsMime || !sawJsTitle)
        {
            throw new InvalidOperationException($"Embedded resource '{ResourceName}' is missing one or more required placeholders.");
        }

        string suffix = raw[cursor..];
        baseLength += suffix.Length;
        return (segments.ToArray(), suffix, baseLength);
    }
}
