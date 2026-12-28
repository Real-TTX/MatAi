using SkiaSharp;

namespace MatAi.Core.Files;

/// <summary>What became of a picture: its size upright, or why it is not taken (<see cref="Refusal"/>) or cannot be decoded (<see cref="Note"/>).</summary>
public sealed record ImageResult(int Width = 0, int Height = 0, string? Refusal = null, string? Note = null);

/// <summary>
/// The two pictures made from a picture of a person: one for the model (at most <see cref="ModelSide"/> on its long side) and a thumbnail. Both are decoded, turned
/// upright and encoded again, so that nothing of the original but its pixels is left: no place, no camera, no comment reaches a provider. One picture at a time is
/// decoded, and none larger than <see cref="MaxPixels"/>: a small file may unpack to gigabytes.
/// </summary>
public static class ImageVariants
{
    public const int ModelSide = 2048;
    public const int ThumbSide = 480;
    public const long MaxPixels = 60_000_000;

    /// <summary>A picture with transparency larger than this goes as a JPEG on white: the providers cap a picture at about 5 MB.</summary>
    private const int MaxPngBytes = 3_000_000;

    private static readonly SemaphoreSlim OneAtATime = new(1);

    /// <summary>Decodes the picture at <paramref name="source"/> once and writes both variants.</summary>
    public static async Task<ImageResult> MakeAsync(string source, string modelPath, string thumbPath, CancellationToken ct = default)
    {
        await OneAtATime.WaitAsync(ct);
        try
        {
            return await Task.Run(() => Make(source, modelPath, thumbPath), CancellationToken.None);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    /// <summary>The type of an encoded variant by its first bytes (JPEG, or PNG when it is transparent).</summary>
    public static string MediaTypeOf(ReadOnlySpan<byte> bytes) => bytes.Length > 0 && bytes[0] == 0x89 ? "image/png" : "image/jpeg";

    private static ImageResult Make(string source, string modelPath, string thumbPath)
    {
        using var codec = SKCodec.Create(source);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
        {
            return new ImageResult(Note: "The picture is broken.");
        }

        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if ((long)width * height > MaxPixels)
        {
            return new ImageResult(Refusal: $"The picture has {(long)width * height / 1_000_000} megapixels; at most {MaxPixels / 1_000_000} are taken.");
        }

        var target = Math.Min(ModelSide, Math.Max(width, height));
        using var decoded = Decode(codec, target);
        if (decoded is null)
        {
            return new ImageResult(Note: "The picture is broken.");
        }

        var origin = codec.EncodedOrigin;
        using var model = Upright(decoded, origin, target);
        File.WriteAllBytes(modelPath, Encode(model, 85));
        using var thumb = Upright(model, SKEncodedOrigin.TopLeft, Math.Min(ThumbSide, target));
        File.WriteAllBytes(thumbPath, Encode(thumb, 80));
        return Turned(origin) ? new ImageResult(height, width) : new ImageResult(width, height);
    }

    /// <summary>The pixels, for a JPEG already scaled down while it is decoded (never below <paramref name="side"/>).</summary>
    private static SKBitmap? Decode(SKCodec codec, int side)
    {
        var size = codec.Info.Size;
        for (var eighths = 1; eighths < 8; eighths++)
        {
            var scaled = codec.GetScaledDimensions(eighths / 8f);
            if (Math.Max(scaled.Width, scaled.Height) >= side)
            {
                size = scaled;
                break;
            }
        }

        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul);
        var bitmap = new SKBitmap();
        if (!bitmap.TryAllocPixels(info))
        {
            bitmap.Dispose();
            return null;
        }

        // A picture that ends too early shows what is there.
        if (codec.GetPixels(info, bitmap.GetPixels()) is SKCodecResult.Success or SKCodecResult.IncompleteInput)
        {
            return bitmap;
        }

        bitmap.Dispose();
        return null;
    }

    /// <summary>The picture turned as its EXIF orientation says, its long side <paramref name="side"/>.</summary>
    private static SKBitmap Upright(SKBitmap source, SKEncodedOrigin origin, int side)
    {
        var scale = Math.Min(1f, side / (float)Math.Max(source.Width, source.Height));
        var (w, h) = (Math.Max(1, (int)MathF.Round(source.Width * scale)), Math.Max(1, (int)MathF.Round(source.Height * scale)));
        var turned = Turned(origin);
        var result = new SKBitmap(new SKImageInfo(turned ? h : w, turned ? w : h, SKColorType.Rgba8888, source.AlphaType));
        using var canvas = new SKCanvas(result);
        canvas.Clear(SKColors.Transparent);
        // Where the upper left corner and the two axes of the stored picture go.
        canvas.Concat(origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => SKMatrix.Identity,
        });
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        canvas.Flush();
        return result;
    }

    private static byte[] Encode(SKBitmap bitmap, int quality)
    {
        if (bitmap.AlphaType != SKAlphaType.Opaque && Transparent(bitmap))
        {
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            if (png.Size <= MaxPngBytes)
            {
                return png.ToArray();
            }
        }

        using var flat = new SKBitmap(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(flat))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(bitmap, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        }

        using var jpeg = flat.Encode(SKEncodedImageFormat.Jpeg, quality);
        return jpeg.ToArray();
    }

    /// <summary>Whether a pixel lets something through (many pictures have the channel and do not use it).</summary>
    private static bool Transparent(SKBitmap bitmap)
    {
        var pixels = bitmap.GetPixelSpan();
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 255)
            {
                return true;
            }
        }

        return false;
    }

    private static bool Turned(SKEncodedOrigin origin) => origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
}
