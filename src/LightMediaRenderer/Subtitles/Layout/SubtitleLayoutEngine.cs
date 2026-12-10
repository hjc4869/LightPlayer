using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using LightMediaRenderer.Contracts;
using LightMediaRenderer.Subtitles.Text;
using LightMediaRenderer.Subtitles;
using SkiaSharp;

namespace LightMediaRenderer.Subtitles.Layout;

/// <summary>
/// Shapes the spans of an event and arranges them into lines.
/// </summary>
/// <remarks>
/// Text is cut into wrap candidates before shaping -- whitespace runs, words, and single CJK
/// characters -- and each candidate is shaped on its own. Losing cross-word kerning is invisible in
/// practice and it buys a greedy line breaker that never has to re-shape, plus a shaping cache whose
/// keys are words rather than whole sentences.
/// </remarks>
internal sealed class SubtitleLayoutEngine : IDisposable
{
    private readonly SubtitleFontCache fonts = new();
    private readonly TextShaper shaper = new();
    private readonly List<Piece> pieces = [];
    private readonly List<(Piece Piece, float Offset)> joined = [];
    private bool quantizeGlyphs;

    public EventLayout Layout(SegmentedEvent segmented, AssScriptInfo info)
    {
        quantizeGlyphs = segmented.IsAnimated;
        var layout = new EventLayout
        {
            Alignment = segmented.Alignment,
            HasPosition = segmented.HasPosition,
            PositionX = (float)segmented.PositionX,
            PositionY = (float)segmented.PositionY,
            Angle = (float)segmented.Angle,
            AngleX = (float)segmented.AngleX,
            AngleY = (float)segmented.AngleY,
            ShearX = (float)segmented.ShearX,
            ShearY = (float)segmented.ShearY,
            HasOrigin = segmented.HasOrigin,
            OriginX = (float)segmented.OriginX,
            OriginY = (float)segmented.OriginY,
            HasMove = segmented.HasMove,
            MoveX1 = (float)segmented.MoveX1,
            MoveY1 = (float)segmented.MoveY1,
            MoveX2 = (float)segmented.MoveX2,
            MoveY2 = (float)segmented.MoveY2,
            MoveStart = (float)segmented.MoveStart,
            MoveEnd = (float)segmented.MoveEnd,
            Fade = segmented.Fade,
            Clip = segmented.Clip,
            ClipPath = BuildClipPath(segmented.Clip),
            IsAnimated = segmented.IsAnimated,
            AnimationStart = segmented.AnimationStart,
            AnimationEnd = segmented.AnimationEnd,
            MarginL = segmented.MarginL,
            MarginR = segmented.MarginR,
            MarginV = segmented.MarginV,
        };

        BuildPieces(segmented);

        float maxWidth = Math.Max(1f, info.PlayResX - segmented.MarginL - segmented.MarginR);
        bool wrap = segmented.WrapStyle != 2;
        Pack(layout, maxWidth, wrap);
        Arrange(layout);
        MeasureKaraoke(layout);
        return layout;
    }

    /// <summary>Builds the <c>\clip</c> shape in script coordinates, or <c>null</c> for none.</summary>
    private static SKPath? BuildClipPath(SubtitleClip? clip)
    {
        if (clip is null || clip.IsRectangle || clip.Drawing is null)
            return null;

        SKPath? path = DrawingParser.Parse(clip.Drawing);
        if (path is null)
            return null;

        float unit = DrawingUnit(clip.DrawingScale);
        if (unit != 1f)
            path.Transform(SKMatrix.CreateScale(unit, unit));
        return path;
    }

    /// <summary>
    /// One drawing unit, <c>1 / 2^(scale - 1)</c>. The exponent wraps at 32 as in libass, and a
    /// power that wraps negative draws nothing rather than a mirrored shape.
    /// </summary>
    private static float DrawingUnit(int scale)
    {
        int divisor = 1 << (Math.Max(1, scale) - 1);
        return divisor > 0 ? 1f / divisor : 0f;
    }

    /// <summary>Past the font cache's limit, disposes the sized fonts none of <paramref name="layouts"/> draws with.</summary>
    public void TrimFonts(IEnumerable<EventLayout> layouts)
    {
        if (!fonts.HasExcessSizedFonts)
            return;

        var inUse = new HashSet<SKFont>(ReferenceEqualityComparer.Instance);
        foreach (EventLayout layout in layouts)
        {
            foreach (LayoutLine line in layout.Lines)
            {
                foreach (LayoutRun run in line.Runs)
                {
                    if (run.Font is not null)
                        inUse.Add(run.Font);
                }
            }
        }

        fonts.RemoveSizedFontsExcept(inUse);
    }

    public void Dispose()
    {
        shaper.Dispose();
        fonts.Dispose();
    }

    /// <summary>Turns spans into shaped wrap candidates.</summary>
    private void BuildPieces(SegmentedEvent segmented)
    {
        pieces.Clear();
        SpanStyle? lastStyle = null;

        foreach (SubtitleSpan span in segmented.Spans)
        {
            if (span.IsLineBreak)
            {
                // \n only breaks where wrapping is switched off; elsewhere it behaves as a space.
                if (span.IsHardBreak || segmented.WrapStyle == 2)
                    pieces.Add(Piece.Break());
                else if (lastStyle is not null)
                    pieces.Add(Measure(lastStyle, " "));
                continue;
            }

            SpanStyle style = span.Style!;
            lastStyle = style;

            if (span.IsDrawing)
            {
                pieces.Add(MeasureDrawing(style, span.Text));
                continue;
            }

            foreach (Range range in EnumerateTokens(span.Text))
            {
                string token = span.Text[range];
                if (token.Length == 0)
                    continue;

                AddToken(style, token);
            }
        }
    }

    /// <summary>
    /// Turns a <c>\p</c> block into a piece whose path already sits on the baseline.
    /// </summary>
    /// <remarks>
    /// Drawings are sized by the <c>\p</c> scale and <c>\fscx</c>/<c>\fscy</c> alone -- the font size
    /// has no say. VSFilter hangs the bottom of the shape's bounding box off the baseline, and
    /// <c>\pbo</c> then pushes it back down; libass reproduces that, so this does too.
    /// </remarks>
    private static Piece MeasureDrawing(SpanStyle style, string commands)
    {
        SKPath? path = DrawingParser.Parse(commands);
        if (path is null)
            return Piece.Empty(style);

        SKRect bounds = path.Bounds;
        float unit = DrawingUnit(style.DrawingScale);
        float scaleX = unit * (float)style.ScaleX;
        float scaleY = unit * (float)style.ScaleY;
        float shift = bounds.Height - (float)style.DrawingBaselineOffset;

        var transform = SKMatrix.CreateScale(scaleX, scaleY);
        transform = SKMatrix.Concat(transform, SKMatrix.CreateTranslation(0, -shift));
        path.Transform(transform);

        return new Piece(
            style,
            commands,
            IsSpace: false,
            IsBreak: false,
            Font: null,
            Path: path,
            Glyphs: [],
            Width: bounds.Width * scaleX,
            Ascent: Math.Max(0, bounds.Height - (float)style.DrawingBaselineOffset) * scaleY,
            Descent: Math.Max(0, (float)style.DrawingBaselineOffset) * scaleY,
            EmSize: 0);
    }

    /// <summary>
    /// Measures a wrap candidate, cut into runs that each stay in the face resolved for them, so a
    /// character the leading face lacks falls back instead of drawing as a missing glyph.
    /// </summary>
    private void AddToken(SpanStyle style, string token)
    {
        int start = 0;
        SubtitleFont? current = Resolve(style, token, 0, out int index);
        while (index < token.Length)
        {
            Rune.DecodeFromUtf16(token.AsSpan(index), out Rune rune, out int length);
            if (!IsAttached(rune))
            {
                SubtitleFont? font = fonts.Resolve(style.FontName, style.Bold, style.Italic, style.Script, rune.Value);
                if (!ReferenceEquals(font, current))
                {
                    pieces.Add(Measure(style, token[start..index], current, start > 0));
                    start = index;
                    current = font;
                }
            }

            index += length;
        }

        pieces.Add(Measure(style, token[start..], current, start > 0));
    }

    private SubtitleFont? Resolve(SpanStyle style, string text, int index, out int next)
    {
        Rune.DecodeFromUtf16(text.AsSpan(index), out Rune rune, out int length);
        next = index + length;
        return fonts.Resolve(style.FontName, style.Bold, style.Italic, style.Script, rune.Value);
    }

    /// <summary>Marks, joiners, selectors and emoji modifiers shape with the character before them.</summary>
    private static bool IsAttached(Rune rune)
        => rune.Value is >= 0x1F3FB and <= 0x1F3FF
            || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark
                or UnicodeCategory.Format;

    private Piece Measure(SpanStyle style, string token)
        => Measure(style, token, Resolve(style, token, 0, out _), continues: false);

    private Piece Measure(SpanStyle style, string token, SubtitleFont? font, bool continues)
    {
        bool isSpace = IsBreakingSpace(token[0]);
        if (font is null)
            return Piece.Empty(style);

        bool vertical = SubtitleFontCache.IsVertical(style.FontName);
        ShapedGlyph[] glyphs = shaper.Shape(font, token, vertical);

        // ASS font sizes measure the OS/2 window height, not the em square.
        double emSize = style.FontSize / font.DesignHeight;
        SKFont sized = fonts.GetSizedFont(font, emSize, style.ScaleX, style.ScaleY, style.Italic, quantizeGlyphs);

        float advanceScale = (float)(emSize * style.ScaleX);
        float spacing = (float)(style.Spacing * style.ScaleX);
        float width = 0;
        foreach (ShapedGlyph glyph in glyphs)
            width += (glyph.Advance * advanceScale) + spacing;

        // The line box is exactly the font size tall, split by the font's window metrics.
        float ascent = (float)(style.FontSize * font.AscentRatio * style.ScaleY);
        float descent = (float)(style.FontSize * (1 - font.AscentRatio) * style.ScaleY);

        // Turned glyphs cannot go in a text blob, which positions but never rotates.
        SKPath? path = !isSpace && HasRotated(glyphs)
            ? BuildTurnedPath(fonts.GetSizedFont(font, emSize, 1, 1, style.Italic), font, glyphs, style, emSize)
            : null;

        return new Piece(style, token, isSpace, false, sized, path, glyphs, width, ascent, descent, emSize, continues);
    }

    private static bool HasRotated(ShapedGlyph[] glyphs)
    {
        foreach (ShapedGlyph glyph in glyphs)
        {
            if (glyph.Rotated)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Lays a run out horizontally, but with every <c>@</c> font glyph turned a quarter turn.
    /// </summary>
    /// <remarks>
    /// This is all an <c>@</c> font does: the line itself still runs left to right, and it is the
    /// <c>\frz</c> the script pairs with the font that stands the line up. Turning the glyphs the
    /// other way is what leaves them upright once that rotation is applied -- without it the whole
    /// line, characters and all, ends up lying on its side.
    ///
    /// The glyphs are turned at their natural size and the <c>\fscx</c>/<c>\fscy</c> scale is applied
    /// to the finished run, so the scale acts on the turned shape rather than the upright one, which
    /// is the order VSFilter used.
    /// </remarks>
    private static SKPath BuildTurnedPath(SKFont plain, SubtitleFont font, ShapedGlyph[] glyphs, SpanStyle style, double emSize)
    {
        using var builder = new SKPathBuilder();
        float scale = (float)emSize;
        float spacing = (float)style.Spacing;
        float descender = (float)(font.DescenderRatio * emSize);
        float pen = 0;

        foreach (ShapedGlyph glyph in glyphs)
        {
            using SKPath? outline = plain.GetGlyphPath(glyph.Glyph);
            if (outline is not null && !outline.IsEmpty)
            {
                SKMatrix place = SKMatrix.CreateTranslation(pen + (glyph.OffsetX * scale), glyph.OffsetY * scale);
                if (glyph.Rotated)
                {
                    // Anticlockwise on screen, so the glyph's top ends up at the near end of the
                    // advance and a \frz270 brings it back upright.
                    float shift = (glyph.Advance * scale) + descender;
                    place = SKMatrix.Concat(place, new SKMatrix(0, 1, shift, -1, 0, -descender, 0, 0, 1));
                }

                outline.Transform(place);
                builder.AddPath(outline);
            }

            pen += (glyph.Advance * scale) + spacing;
        }

        SKPath result = builder.Detach();
        result.Transform(SKMatrix.CreateScale((float)style.ScaleX, (float)style.ScaleY));
        return result;
    }

    /// <summary>Greedy line breaking over the measured pieces.</summary>
    private void Pack(EventLayout layout, float maxWidth, bool wrap)
    {
        var current = new LayoutLine();
        var pending = new List<Piece>();
        float pendingWidth = 0;
        float lineWidth = 0;
        float defaultAscent = 0;
        float defaultDescent = 0;

        // Empty lines still take up space, so they borrow the metrics of the event's first font.
        foreach (Piece piece in pieces)
        {
            if (piece.IsBreak || piece.Font is null)
                continue;
            defaultAscent = piece.Ascent;
            defaultDescent = piece.Descent;
            break;
        }

        void Commit()
        {
            FlushJoined();
            if (current.Runs.Count == 0)
            {
                current.Ascent = defaultAscent;
                current.Descent = defaultDescent;
            }

            current.Width = lineWidth;
            layout.Lines.Add(current);
            current = new LayoutLine();
            pending.Clear();
            pendingWidth = 0;
            lineWidth = 0;
        }

        void FlushJoined()
        {
            if (joined.Count == 0)
                return;

            current.Runs.Add(BuildRun(joined));
            joined.Clear();
        }

        void Append(Piece piece)
        {
            if (piece.Path is not null)
            {
                FlushJoined();
                current.Runs.Add(BuildPathRun(piece, lineWidth));
            }
            else if (piece.Font is not null && piece.Glyphs.Length > 0)
            {
                // Every word is shaped on its own, but a line of one style draws as a single blob.
                if (joined.Count > 0 && !CanJoin(joined[0].Piece, piece))
                    FlushJoined();
                joined.Add((piece, lineWidth));
            }

            current.Ascent = Math.Max(current.Ascent, piece.Ascent);
            current.Descent = Math.Max(current.Descent, piece.Descent);
            lineWidth += piece.Width;
        }

        joined.Clear();
        for (int index = 0; index < pieces.Count; index++)
        {
            Piece piece = pieces[index];
            if (piece.IsBreak)
            {
                // Trailing spaces before an explicit break never widen the line.
                Commit();
                continue;
            }

            if (piece.IsSpace)
            {
                pending.Add(piece);
                pendingWidth += piece.Width;
                continue;
            }

            if (wrap && !piece.Continues && (current.Runs.Count > 0 || joined.Count > 0) &&
                lineWidth + pendingWidth + WordWidth(index) > maxWidth)
            {
                Commit();
                Append(piece);
                continue;
            }

            foreach (Piece space in pending)
                Append(space);
            pending.Clear();
            pendingWidth = 0;
            Append(piece);
        }

        Commit();
    }

    /// <summary>Width of the piece at <paramref name="index"/> and the pieces that continue its word.</summary>
    private float WordWidth(int index)
    {
        float width = pieces[index].Width;
        while (++index < pieces.Count && pieces[index].Continues)
            width += pieces[index].Width;
        return width;
    }

    private static bool CanJoin(Piece first, Piece next)
        => ReferenceEquals(first.Style, next.Style) && ReferenceEquals(first.Font, next.Font);

    private static LayoutRun BuildPathRun(Piece piece, float offsetX) => new()
    {
        Style = piece.Style,
        Path = piece.Path,
        Font = piece.Font,
        OffsetX = offsetX,
        Width = piece.Width,
    };

    /// <summary>Concatenates consecutive pieces of one style and font into a single glyph run.</summary>
    private static LayoutRun BuildRun(List<(Piece Piece, float Offset)> parts)
    {
        Piece first = parts[0].Piece;
        float start = parts[0].Offset;
        int count = 0;
        foreach ((Piece piece, _) in parts)
            count += piece.Glyphs.Length;

        var positions = new SKPoint[count];
        var ids = new ushort[count];
        float advanceScale = (float)(first.EmSize * first.Style.ScaleX);
        float verticalScale = (float)(first.EmSize * first.Style.ScaleY);
        float spacing = (float)(first.Style.Spacing * first.Style.ScaleX);
        float width = 0;
        int index = 0;

        foreach ((Piece piece, float offset) in parts)
        {
            float pen = offset - start;
            foreach (ShapedGlyph glyph in piece.Glyphs)
            {
                ids[index] = glyph.Glyph;
                positions[index] = new SKPoint(pen + (glyph.OffsetX * advanceScale), glyph.OffsetY * verticalScale);
                pen += (glyph.Advance * advanceScale) + spacing;
                index++;
            }

            width += piece.Width;
        }

        return new LayoutRun
        {
            Style = first.Style,
            Font = first.Font!,
            GlyphIndices = ids,
            GlyphPositions = positions,
            OffsetX = start,
            Width = width,
        };
    }

    /// <summary>Stacks the lines and applies the horizontal alignment inside the block.</summary>
    private static void Arrange(EventLayout layout)
    {
        float width = 0;
        float height = 0;
        foreach (LayoutLine line in layout.Lines)
        {
            line.OffsetY = height;
            height += line.Height;
            width = Math.Max(width, line.Width);
        }

        layout.Width = width;
        layout.Height = height;

        foreach (LayoutLine line in layout.Lines)
        {
            line.OffsetX = layout.HorizontalAlignment switch
            {
                1 => (width - line.Width) / 2f,
                2 => width - line.Width,
                _ => 0f,
            };
        }
    }

    /// <summary>
    /// Records where each run sits inside its karaoke syllable.
    /// </summary>
    /// <remarks>
    /// A syllable is cut into several runs by word wrapping, but <c>\kf</c> has to sweep across the
    /// whole of it, so every run needs the syllable's total width and its own offset into it. Runs of
    /// one syllable share a <see cref="SpanStyle"/> instance, which makes them trivial to group.
    /// </remarks>
    private static void MeasureKaraoke(EventLayout layout)
    {
        SpanStyle? syllable = null;
        float width = 0;
        var runs = new List<LayoutRun>();

        void Close()
        {
            foreach (LayoutRun run in runs)
                run.KaraokeWidth = width;
            runs.Clear();
            width = 0;
        }

        foreach (LayoutLine line in layout.Lines)
        {
            foreach (LayoutRun run in line.Runs)
            {
                if (run.Style.Karaoke == KaraokeMode.None)
                    continue;

                if (!ReferenceEquals(run.Style, syllable))
                {
                    Close();
                    syllable = run.Style;
                }

                run.KaraokeOffset = width;
                runs.Add(run);
                width += run.Width;
            }
        }

        Close();
    }

    /// <summary>
    /// Splits text into wrap candidates: whitespace runs, single CJK characters, and words.
    /// </summary>
    private static IEnumerable<Range> EnumerateTokens(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            int start = i;
            if (IsBreakingSpace(text[i]))
            {
                while (i < text.Length && IsBreakingSpace(text[i]))
                    i++;
            }
            else if (IsIdeographic(text[i]))
            {
                i++;
            }
            else
            {
                while (i < text.Length && !IsBreakingSpace(text[i]) && !IsIdeographic(text[i]))
                    i++;
            }

            yield return new Range(start, i);
        }
    }

    private static bool IsBreakingSpace(char c) => char.IsWhiteSpace(c) && c != '\u00A0';

    /// <summary>CJK text has no spaces, so every ideograph is its own break opportunity.</summary>
    private static bool IsIdeographic(char c)
        => c is (>= '\u2E80' and <= '\u9FFF')
            or (>= '\uAC00' and <= '\uD7AF')
            or (>= '\uF900' and <= '\uFAFF')
            or (>= '\uFF00' and <= '\uFF60')
            or (>= '\uFFE0' and <= '\uFFE6');

    /// <param name="Continues">Set on the later font runs of one word, which no line may break before.</param>
    private readonly record struct Piece(
        SpanStyle Style,
        string Text,
        bool IsSpace,
        bool IsBreak,
        SKFont? Font,
        SKPath? Path,
        ShapedGlyph[] Glyphs,
        float Width,
        float Ascent,
        float Descent,
        double EmSize,
        bool Continues = false)
    {
        public static Piece Break() => new(null!, string.Empty, false, true, null, null, [], 0, 0, 0, 0);

        public static Piece Empty(SpanStyle style) => new(style, string.Empty, false, false, null, null, [], 0, 0, 0, 0);
    }
}
