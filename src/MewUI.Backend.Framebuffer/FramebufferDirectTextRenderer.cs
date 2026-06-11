using System.Runtime.InteropServices;

using Aprillz.MewUI.Native.FreeType;
using Aprillz.MewUI.Rendering.FreeType;

using FT = Aprillz.MewUI.Native.FreeType.FreeType;

namespace Aprillz.MewUI.Rendering.Framebuffer;

public static unsafe class FramebufferDirectTextRenderer
{
    public static bool DrawText(
        Span<byte> destination,
        int destinationWidth,
        int destinationHeight,
        int destinationStrideBytes,
        int x,
        int y,
        int width,
        int height,
        ReadOnlySpan<char> text,
        IFont font,
        Color color,
        TextAlignment horizontalAlignment)
    {
        if (destination.IsEmpty || text.IsEmpty || color.A == 0 || width <= 0 || height <= 0)
        {
            return true;
        }

        if (font is not FreeTypeFont freeTypeFont)
        {
            return false;
        }

        var face = FreeTypeFaceCache.Instance.Get(
            freeTypeFont.FontPath,
            freeTypeFont.PixelHeight,
            freeTypeFont.Weight,
            freeTypeFont.IsItalic);

        var clipLeft = Math.Clamp(x, 0, destinationWidth);
        var clipTop = Math.Clamp(y, 0, destinationHeight);
        var clipRight = Math.Clamp(x + width, 0, destinationWidth);
        var clipBottom = Math.Clamp(y + height, 0, destinationHeight);
        if (clipLeft >= clipRight || clipTop >= clipBottom)
        {
            return true;
        }

        var textWidth = MeasureTextWidth(text, face);
        var penX = horizontalAlignment switch
        {
            TextAlignment.Center => x + Math.Max(0, (width - textWidth) / 2),
            TextAlignment.Right => x + Math.Max(0, width - textWidth),
            _ => x
        };

        var lineHeight = Math.Max(1, (int)Math.Round(freeTypeFont.PixelHeight * 1.25));
        var penY = y + Math.Max(0, (height - lineHeight) / 2);
        var baselineY = penY + freeTypeFont.PixelHeight;

        var flags = FreeTypeLoad.FT_LOAD_DEFAULT | FreeTypeLoad.FT_LOAD_TARGET_LIGHT;
        uint prevGlyph = 0;

        lock (face.SyncRoot)
        {
            for (var i = 0; i < text.Length; i++)
            {
                var code = ReadCodePoint(text, ref i);
                if (code is '\r' or '\n')
                {
                    continue;
                }

                var glyph = face.GetGlyphIndex(code);
                if (glyph != 0 && prevGlyph != 0)
                {
                    penX += GetKerningPx(face.Face, prevGlyph, glyph);
                }

                prevGlyph = glyph;
                if (FT.FT_Load_Char(face.Face, code, flags) == 0)
                {
                    var slotPtr = face.GetGlyphSlotPointer();
                    if (slotPtr != 0 && FT.FT_Get_Glyph(slotPtr, out var glyphPtr) == 0 && glyphPtr != 0)
                    {
                        var bmpGlyphPtr = glyphPtr;
                        try
                        {
                            if (FT.FT_Glyph_To_Bitmap(ref bmpGlyphPtr, FreeTypeRenderMode.FT_RENDER_MODE_NORMAL, origin: 0, destroy: false) == 0 && bmpGlyphPtr != 0)
                            {
                                var bmpGlyph = Marshal.PtrToStructure<FT_BitmapGlyphRec>(bmpGlyphPtr);
                                BlitGlyph(
                                    bmpGlyph.bitmap,
                                    (int)bmpGlyph.bitmap.width,
                                    (int)bmpGlyph.bitmap.rows,
                                    penX + bmpGlyph.left,
                                    baselineY - bmpGlyph.top,
                                    destination,
                                    destinationWidth,
                                    destinationHeight,
                                    destinationStrideBytes,
                                    clipLeft,
                                    clipTop,
                                    clipRight,
                                    clipBottom,
                                    color);
                            }
                        }
                        finally
                        {
                            if (bmpGlyphPtr != 0 && bmpGlyphPtr != glyphPtr)
                            {
                                FT.FT_Done_Glyph(bmpGlyphPtr);
                            }

                            FT.FT_Done_Glyph(glyphPtr);
                        }
                    }
                }

                penX += face.GetAdvancePx(code);
                if (penX >= clipRight)
                {
                    break;
                }
            }
        }

        return true;
    }

    private static int MeasureTextWidth(ReadOnlySpan<char> text, FreeTypeFaceCache.FaceEntry face)
    {
        var width = 0;
        uint prevGlyph = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var code = ReadCodePoint(text, ref i);
            if (code is '\r' or '\n')
            {
                continue;
            }

            var glyph = face.GetGlyphIndex(code);
            if (glyph != 0 && prevGlyph != 0)
            {
                width += GetKerningPx(face.Face, prevGlyph, glyph);
            }

            prevGlyph = glyph;
            width += face.GetAdvancePx(code);
        }

        return width;
    }

    private static uint ReadCodePoint(ReadOnlySpan<char> text, ref int index)
    {
        var ch = text[index];
        if (char.IsHighSurrogate(ch) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
        {
            var code = (uint)char.ConvertToUtf32(ch, text[index + 1]);
            index++;
            return code;
        }

        return ch;
    }

    private static int GetKerningPx(nint face, uint leftGlyph, uint rightGlyph)
    {
        if (leftGlyph == 0 || rightGlyph == 0)
        {
            return 0;
        }

        return FT.FT_Get_Kerning(face, leftGlyph, rightGlyph, FreeTypeKerning.FT_KERNING_DEFAULT, out var kerning) == 0
            ? (int)Math.Round((long)kerning.x / 64.0)
            : 0;
    }

    private static void BlitGlyph(
        FT_Bitmap bitmap,
        int glyphWidth,
        int glyphHeight,
        int destinationX,
        int destinationY,
        Span<byte> destination,
        int destinationWidth,
        int destinationHeight,
        int destinationStrideBytes,
        int clipLeft,
        int clipTop,
        int clipRight,
        int clipBottom,
        Color color)
    {
        if (bitmap.buffer == null || glyphWidth <= 0 || glyphHeight <= 0 || bitmap.pitch == 0)
        {
            return;
        }

        if (bitmap.pixel_mode != 2)
        {
            return;
        }

        var sourceRed = color.R;
        var sourceGreen = color.G;
        var sourceBlue = color.B;
        var sourceAlpha = color.A;

        for (var glyphY = 0; glyphY < glyphHeight; glyphY++)
        {
            var dy = destinationY + glyphY;
            if (dy < clipTop || dy >= clipBottom || (uint)dy >= (uint)destinationHeight)
            {
                continue;
            }

            var sourceRow = bitmap.buffer + glyphY * bitmap.pitch;
            var destinationRow = dy * destinationStrideBytes;

            for (var glyphX = 0; glyphX < glyphWidth; glyphX++)
            {
                var dx = destinationX + glyphX;
                if (dx < clipLeft || dx >= clipRight || (uint)dx >= (uint)destinationWidth)
                {
                    continue;
                }

                var coverage = sourceRow[glyphX];
                if (coverage == 0)
                {
                    continue;
                }

                var alpha = coverage * sourceAlpha / 255;
                var invAlpha = 255 - alpha;
                var offset = destinationRow + dx * FramebufferPixelOperations.Bgra32BytesPerPixel;

                destination[offset + 0] = (byte)((sourceBlue * alpha + destination[offset + 0] * invAlpha + 127) / 255);
                destination[offset + 1] = (byte)((sourceGreen * alpha + destination[offset + 1] * invAlpha + 127) / 255);
                destination[offset + 2] = (byte)((sourceRed * alpha + destination[offset + 2] * invAlpha + 127) / 255);
                destination[offset + 3] = 255;
            }
        }
    }
}
