#if ANDROID
using Android.Graphics;
using Android.Media;
using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Servicios;

public partial class ImagePreprocessorService
{
    /// <summary>
    /// Preprocesa la imagen en Android: corrige orientación EXIF, redimensiona (máx. ~2000 px),
    /// recorta bordes uniformes y aplica escala de grises + aumento de contraste nativo con <see cref="ColorMatrix"/>.
    /// </summary>
    protected virtual Task<OperationResult<byte[]>> PreprocessPlatformBytesAsync(
        byte[] imageBytes,
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var bitmap = BitmapFactory.DecodeByteArray(imageBytes, 0, imageBytes.Length);
                if (bitmap is null)
                {
                    return OperationResult<byte[]>.Failure(
                        "No se pudo decodificar la imagen en Android.",
                        "ANDROID_DECODE_FAILED");
                }

                var current = bitmap;
                var shouldDisposeCurrent = false;

                try
                {
                    // 1. Corrección de orientación EXIF y redimensionado en una sola transformación Matrix
                    var matrix = new Matrix();
                    var needsTransform = false;

                    if (options.FixExifOrientation)
                    {
                        var orientation = ReadExifOrientation(imageBytes);
                        needsTransform |= ApplyExifMatrix(matrix, orientation);
                    }

                    var maxEdge = Math.Max(current.Width, current.Height);
                    var targetMaxEdge = options.MaxLongEdgePx > 0 ? options.MaxLongEdgePx : 2000;
                    if (maxEdge > targetMaxEdge)
                    {
                        var scale = (float)targetMaxEdge / maxEdge;
                        matrix.PostScale(scale, scale);
                        needsTransform = true;
                    }

                    if (needsTransform)
                    {
                        var transformed = Bitmap.CreateBitmap(current, 0, 0, current.Width, current.Height, matrix, true);
                        if (transformed is not null && !ReferenceEquals(transformed, current))
                        {
                            if (shouldDisposeCurrent)
                            {
                                current.Dispose();
                            }

                            current = transformed;
                            shouldDisposeCurrent = true;
                        }
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    // 2. Recorte ligero de bordes oscuros/uniformes cuando está habilitado
                    if (options.CropDocumentBorders)
                    {
                        var cropped = TryCropUniformBorders(current);
                        if (cropped is not null && !ReferenceEquals(cropped, current))
                        {
                            if (shouldDisposeCurrent)
                            {
                                current.Dispose();
                            }

                            current = cropped;
                            shouldDisposeCurrent = true;
                        }
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    // 3. Escala de grises y aumento de contraste con ColorMatrix
                    if (options.ConvertToGrayscale || options.EnhanceContrast)
                    {
                        var adjusted = ApplyGrayscaleAndContrast(
                            current,
                            options.ConvertToGrayscale,
                            options.EnhanceContrast ? options.ContrastFactor : 1.0f);

                        if (adjusted is not null && !ReferenceEquals(adjusted, current))
                        {
                            if (shouldDisposeCurrent)
                            {
                                current.Dispose();
                            }

                            current = adjusted;
                            shouldDisposeCurrent = true;
                        }
                    }

                    using var outputStream = new MemoryStream();
                    current.Compress(Bitmap.CompressFormat.Jpeg!, 92, outputStream);
                    return OperationResult<byte[]>.Success(outputStream.ToArray());
                }
                finally
                {
                    if (shouldDisposeCurrent)
                    {
                        current.Dispose();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return OperationResult<byte[]>.Cancelled();
            }
            catch (Exception ex)
            {
                return OperationResult<byte[]>.Failure(
                    $"Error en el preprocesamiento de imagen Android: {ex.Message}",
                    "ANDROID_PREPROCESS_ERROR",
                    ex);
            }
        }, cancellationToken);
    }

    private static int ReadExifOrientation(byte[] imageBytes)
    {
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(24))
            {
                return (int)Orientation.Normal;
            }

            using var ms = new MemoryStream(imageBytes);
            using var exif = new ExifInterface(ms);
            return exif.GetAttributeInt(ExifInterface.TagOrientation, (int)Orientation.Normal);
        }
        catch
        {
            return (int)Orientation.Normal;
        }
    }

    private static bool ApplyExifMatrix(Matrix matrix, int exifOrientation)
    {
        switch ((Orientation)exifOrientation)
        {
            case Orientation.Rotate90:
                matrix.PostRotate(90);
                return true;
            case Orientation.Rotate180:
                matrix.PostRotate(180);
                return true;
            case Orientation.Rotate270:
                matrix.PostRotate(270);
                return true;
            case Orientation.FlipHorizontal:
                matrix.PostScale(-1, 1);
                return true;
            case Orientation.FlipVertical:
                matrix.PostScale(1, -1);
                return true;
            case Orientation.Transpose:
                matrix.PostRotate(90);
                matrix.PostScale(-1, 1);
                return true;
            case Orientation.Transverse:
                matrix.PostRotate(270);
                matrix.PostScale(-1, 1);
                return true;
            default:
                return false;
        }
    }

    private static Bitmap? ApplyGrayscaleAndContrast(Bitmap source, bool grayscale, float contrast)
    {
        var output = Bitmap.CreateBitmap(source.Width, source.Height, Bitmap.Config.Argb8888!);
        if (output is null)
        {
            return null;
        }

        using var canvas = new Canvas(output);
        using var paint = new global::Android.Graphics.Paint(PaintFlags.AntiAlias | PaintFlags.FilterBitmap);
        using var combinedMatrix = new ColorMatrix();

        if (grayscale)
        {
            combinedMatrix.SetSaturation(0f);
        }

        if (Math.Abs(contrast - 1.0f) > 0.01f)
        {
            var translate = (-0.5f * contrast + 0.5f) * 255f;
            using var contrastMatrix = new ColorMatrix(new float[]
            {
                contrast, 0, 0, 0, translate,
                0, contrast, 0, 0, translate,
                0, 0, contrast, 0, translate,
                0, 0, 0, 1, 0
            });
            combinedMatrix.PostConcat(contrastMatrix);
        }

        using var filter = new ColorMatrixColorFilter(combinedMatrix);
        paint.SetColorFilter(filter);
        canvas.DrawBitmap(source, 0, 0, paint);
        return output;
    }

    private static Bitmap? TryCropUniformBorders(Bitmap source)
    {
        var width = source.Width;
        var height = source.Height;
        if (width < 200 || height < 200)
        {
            return null;
        }

        // Muestreamos desde los bordes hacia el centro buscando el área clara del papel (luminancia > 95)
        var stepX = Math.Max(4, width / 100);
        var stepY = Math.Max(4, height / 100);
        var maxMarginX = width / 5;
        var maxMarginY = height / 5;

        int left = 0, right = width - 1, top = 0, bottom = height - 1;

        for (var x = 0; x < maxMarginX; x += stepX)
        {
            if (ColumnHasDocumentContent(source, x, height, stepY))
            {
                left = Math.Max(0, x - stepX);
                break;
            }
        }

        for (var x = width - 1; x > width - maxMarginX; x -= stepX)
        {
            if (ColumnHasDocumentContent(source, x, height, stepY))
            {
                right = Math.Min(width - 1, x + stepX);
                break;
            }
        }

        for (var y = 0; y < maxMarginY; y += stepY)
        {
            if (RowHasDocumentContent(source, y, width, stepX))
            {
                top = Math.Max(0, y - stepY);
                break;
            }
        }

        for (var y = height - 1; y > height - maxMarginY; y -= stepY)
        {
            if (RowHasDocumentContent(source, y, width, stepX))
            {
                bottom = Math.Min(height - 1, y + stepY);
                break;
            }
        }

        var newWidth = right - left + 1;
        var newHeight = bottom - top + 1;

        if (newWidth <= width * 0.6 || newHeight <= height * 0.6 ||
            (newWidth >= width - stepX * 2 && newHeight >= height - stepY * 2))
        {
            return null;
        }

        return Bitmap.CreateBitmap(source, left, top, newWidth, newHeight);
    }

    private static bool ColumnHasDocumentContent(Bitmap bmp, int x, int height, int stepY)
    {
        var brightPixels = 0;
        var totalSamples = 0;
        for (var y = height / 8; y < (height * 7) / 8; y += stepY)
        {
            totalSamples++;
            if (GetPixelLuminance(bmp.GetPixel(x, y)) > 110)
            {
                brightPixels++;
            }
        }

        return totalSamples > 0 && brightPixels >= totalSamples * 0.35;
    }

    private static bool RowHasDocumentContent(Bitmap bmp, int y, int width, int stepX)
    {
        var brightPixels = 0;
        var totalSamples = 0;
        for (var x = width / 8; x < (width * 7) / 8; x += stepX)
        {
            totalSamples++;
            if (GetPixelLuminance(bmp.GetPixel(x, y)) > 110)
            {
                brightPixels++;
            }
        }

        return totalSamples > 0 && brightPixels >= totalSamples * 0.35;
    }

    private static int GetPixelLuminance(int argb)
    {
        var r = (argb >> 16) & 0xFF;
        var g = (argb >> 8) & 0xFF;
        var b = argb & 0xFF;
        return (r * 299 + g * 587 + b * 114) / 1000;
    }
}
#endif
