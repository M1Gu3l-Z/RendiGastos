#if WINDOWS
using System.Runtime.InteropServices.WindowsRuntime;
using RendiGastos.Scanit.Modelos;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace RendiGastos.Scanit.Servicios;

public partial class ImagePreprocessorService
{
    /// <summary>
    /// Preprocesa la imagen en Windows utilizando <see cref="BitmapDecoder"/> y <see cref="BitmapEncoder"/>:
    /// corrige orientación EXIF, redimensiona (máx. ~2000 px), recorta bordes uniformes y aplica escala de grises y contraste.
    /// </summary>
    protected virtual async Task<OperationResult<byte[]>> PreprocessPlatformBytesAsync(
        byte[] imageBytes,
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var inMemoryStream = new InMemoryRandomAccessStream();
            await inMemoryStream.WriteAsync(imageBytes.AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
            inMemoryStream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(inMemoryStream).AsTask(cancellationToken).ConfigureAwait(false);

            var origWidth = decoder.OrientedPixelWidth;
            var origHeight = decoder.OrientedPixelHeight;
            var maxEdge = Math.Max(origWidth, origHeight);
            var targetMaxEdge = (uint)(options.MaxLongEdgePx > 0 ? options.MaxLongEdgePx : 2000);

            var transform = new BitmapTransform
            {
                InterpolationMode = BitmapInterpolationMode.Fant
            };

            uint scaledWidth = origWidth;
            uint scaledHeight = origHeight;
            if (maxEdge > targetMaxEdge)
            {
                var scale = (double)targetMaxEdge / maxEdge;
                scaledWidth = Math.Max(1u, (uint)Math.Round(origWidth * scale));
                scaledHeight = Math.Max(1u, (uint)Math.Round(origHeight * scale));
                transform.ScaledWidth = scaledWidth;
                transform.ScaledHeight = scaledHeight;
            }

            var exifMode = options.FixExifOrientation
                ? ExifOrientationMode.RespectExifOrientation
                : ExifOrientationMode.IgnoreExifOrientation;

            var pixelProvider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                exifMode,
                ColorManagementMode.DoNotColorManage).AsTask(cancellationToken).ConfigureAwait(false);

            var pixels = pixelProvider.DetachPixelData();
            int width = (int)scaledWidth;
            int height = (int)scaledHeight;

            cancellationToken.ThrowIfCancellationRequested();

            // 1. Recorte opcional de bordes oscuros/uniformes alrededor del comprobante
            if (options.CropDocumentBorders && width >= 200 && height >= 200)
            {
                var cropped = TryCropPixelBorders(pixels, width, height, out var newW, out var newH);
                if (cropped is not null)
                {
                    pixels = cropped;
                    width = newW;
                    height = newH;
                }
            }

            // 2. Conversión a escala de grises y ajuste de contraste en BGRA8
            if (options.ConvertToGrayscale || options.EnhanceContrast)
            {
                var grayscale = options.ConvertToGrayscale;
                var contrast = options.EnhanceContrast ? options.ContrastFactor : 1.0f;

                for (var i = 0; i <= pixels.Length - 4; i += 4)
                {
                    float b = pixels[i];
                    float g = pixels[i + 1];
                    float r = pixels[i + 2];

                    if (grayscale)
                    {
                        var luma = 0.299f * r + 0.587f * g + 0.114f * b;
                        r = g = b = luma;
                    }

                    if (Math.Abs(contrast - 1.0f) > 0.01f)
                    {
                        r = (((r / 255f) - 0.5f) * contrast + 0.5f) * 255f;
                        g = (((g / 255f) - 0.5f) * contrast + 0.5f) * 255f;
                        b = (((b / 255f) - 0.5f) * contrast + 0.5f) * 255f;
                    }

                    pixels[i] = ClampByte(b);
                    pixels[i + 1] = ClampByte(g);
                    pixels[i + 2] = ClampByte(r);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            using var outStream = new InMemoryRandomAccessStream();
            var propertySet = new BitmapPropertySet
            {
                { "ImageQuality", new BitmapTypedValue(0.92, Windows.Foundation.PropertyType.Single) }
            };

            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outStream, propertySet)
                .AsTask(cancellationToken).ConfigureAwait(false);

            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                (uint)width,
                (uint)height,
                96.0,
                96.0,
                pixels);

            await encoder.FlushAsync().AsTask(cancellationToken).ConfigureAwait(false);

            outStream.Seek(0);
            var outBytes = new byte[outStream.Size];
            await outStream.ReadAsync(outBytes.AsBuffer(), (uint)outBytes.Length, InputStreamOptions.None)
                .AsTask(cancellationToken).ConfigureAwait(false);

            return OperationResult<byte[]>.Success(outBytes);
        }
        catch (OperationCanceledException)
        {
            return OperationResult<byte[]>.Cancelled();
        }
        catch (Exception ex)
        {
            return OperationResult<byte[]>.Failure(
                $"Error en preprocesamiento de imagen Windows: {ex.Message}",
                "WINDOWS_PREPROCESS_ERROR",
                ex);
        }
    }

    private static byte ClampByte(float value) =>
        value <= 0f ? (byte)0 : (value >= 255f ? (byte)255 : (byte)value);

    private static byte[]? TryCropPixelBorders(byte[] pixels, int width, int height, out int croppedWidth, out int croppedHeight)
    {
        croppedWidth = width;
        croppedHeight = height;

        var stepX = Math.Max(4, width / 100);
        var stepY = Math.Max(4, height / 100);
        var maxMarginX = width / 5;
        var maxMarginY = height / 5;

        int left = 0, right = width - 1, top = 0, bottom = height - 1;

        for (var x = 0; x < maxMarginX; x += stepX)
        {
            if (ColumnHasBrightContent(pixels, width, height, x, stepY))
            {
                left = Math.Max(0, x - stepX);
                break;
            }
        }

        for (var x = width - 1; x > width - maxMarginX; x -= stepX)
        {
            if (ColumnHasBrightContent(pixels, width, height, x, stepY))
            {
                right = Math.Min(width - 1, x + stepX);
                break;
            }
        }

        for (var y = 0; y < maxMarginY; y += stepY)
        {
            if (RowHasBrightContent(pixels, width, y, stepX))
            {
                top = Math.Max(0, y - stepY);
                break;
            }
        }

        for (var y = height - 1; y > height - maxMarginY; y -= stepY)
        {
            if (RowHasBrightContent(pixels, width, y, stepX))
            {
                bottom = Math.Min(height - 1, y + stepY);
                break;
            }
        }

        var newW = right - left + 1;
        var newH = bottom - top + 1;
        if (newW <= width * 0.6 || newH <= height * 0.6 ||
            (newW >= width - stepX * 2 && newH >= height - stepY * 2))
        {
            return null;
        }

        var result = new byte[newW * newH * 4];
        var rowBytes = newW * 4;
        for (var row = 0; row < newH; row++)
        {
            var srcOffset = ((top + row) * width + left) * 4;
            var dstOffset = row * rowBytes;
            System.Buffer.BlockCopy(pixels, srcOffset, result, dstOffset, rowBytes);
        }

        croppedWidth = newW;
        croppedHeight = newH;
        return result;
    }

    private static bool ColumnHasBrightContent(byte[] pixels, int width, int height, int x, int stepY)
    {
        var bright = 0;
        var samples = 0;
        for (var y = height / 8; y < (height * 7) / 8; y += stepY)
        {
            samples++;
            var idx = (y * width + x) * 4;
            var luma = (pixels[idx + 2] * 299 + pixels[idx + 1] * 587 + pixels[idx] * 114) / 1000;
            if (luma > 110)
            {
                bright++;
            }
        }

        return samples > 0 && bright >= samples * 0.35;
    }

    private static bool RowHasBrightContent(byte[] pixels, int width, int y, int stepX)
    {
        var bright = 0;
        var samples = 0;
        for (var x = width / 8; x < (width * 7) / 8; x += stepX)
        {
            samples++;
            var idx = (y * width + x) * 4;
            var luma = (pixels[idx + 2] * 299 + pixels[idx + 1] * 587 + pixels[idx] * 114) / 1000;
            if (luma > 110)
            {
                bright++;
            }
        }

        return samples > 0 && bright >= samples * 0.35;
    }
}
#endif
