#if MACCATALYST
using CoreGraphics;
using CoreImage;
using Foundation;
using RendiGastos.Scanit.Modelos;
using UIKit;

namespace RendiGastos.Scanit.Servicios;

public partial class ImagePreprocessorService
{
    /// <summary>
    /// Preprocesa la imagen en iOS y MacCatalyst usando <see cref="UIImage"/>, <see cref="UIGraphicsImageRenderer"/>
    /// y <see cref="CIFilter"/> (<c>CIColorControls</c>): normaliza orientación EXIF, redimensiona (máx. ~2000 px),
    /// convierte a escala de grises e incrementa el contraste.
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

                using var data = NSData.FromArray(imageBytes);
                using var originalImage = UIImage.LoadFromData(data);
                if (originalImage is null || originalImage.CGImage is null)
                {
                    return OperationResult<byte[]>.Failure(
                        "No se pudo decodificar la imagen en iOS/MacCatalyst.",
                        "APPLE_DECODE_FAILED");
                }

                var origWidth = (double)originalImage.Size.Width * originalImage.CurrentScale;
                var origHeight = (double)originalImage.Size.Height * originalImage.CurrentScale;
                var maxEdge = Math.Max(origWidth, origHeight);
                var targetMaxEdge = options.MaxLongEdgePx > 0 ? options.MaxLongEdgePx : 2000;

                var targetWidth = origWidth;
                var targetHeight = origHeight;
                if (maxEdge > targetMaxEdge)
                {
                    var scale = targetMaxEdge / maxEdge;
                    targetWidth = Math.Max(1.0, Math.Round(origWidth * scale));
                    targetHeight = Math.Max(1.0, Math.Round(origHeight * scale));
                }

                // 1. Redibujar con UIGraphicsImageRenderer corrige automáticamente la orientación EXIF y aplica el escalado
                var targetSize = new CGSize(targetWidth, targetHeight);
                var format = UIGraphicsImageRendererFormat.DefaultFormat;
                format.Scale = 1.0f;
                format.Opaque = true;

                using var renderer = new UIGraphicsImageRenderer(targetSize, format);
                using var normalizedImage = renderer.CreateImage(_ =>
                {
                    originalImage.Draw(new CGRect(0, 0, targetWidth, targetHeight));
                });

                cancellationToken.ThrowIfCancellationRequested();

                UIImage finalImage = normalizedImage;
                var disposeFinalImage = false;

                try
                {
                    // 2. Aplicar escala de grises y contraste con CoreImage (CIColorControls)
                    if ((options.ConvertToGrayscale || options.EnhanceContrast) && normalizedImage.CGImage is not null)
                    {
                        using var ciImage = new CIImage(normalizedImage.CGImage);
                        using var colorControls = new CIColorControls
                        {
                            InputImage = ciImage,
                            Saturation = options.ConvertToGrayscale ? 0f : 1f,
                            Contrast = options.EnhanceContrast ? options.ContrastFactor : 1f,
                            Brightness = 0f
                        };

                        using var outputCiImage = colorControls.OutputImage;
                        if (outputCiImage is not null)
                        {
                            using var ciContext = CIContext.FromOptions(null);
                            using var cgImage = ciContext.CreateCGImage(outputCiImage, outputCiImage.Extent);
                            if (cgImage is not null)
                            {
                                finalImage = UIImage.FromImage(cgImage);
                                disposeFinalImage = true;
                            }
                        }
                    }

                    using var jpegData = finalImage.AsJPEG(0.92f);
                    if (jpegData is null)
                    {
                        return OperationResult<byte[]>.Failure(
                            "No se pudo codificar la imagen preprocesada a JPEG en iOS/MacCatalyst.",
                            "APPLE_JPEG_ENCODE_FAILED");
                    }

                    return OperationResult<byte[]>.Success(jpegData.ToArray());
                }
                finally
                {
                    if (disposeFinalImage)
                    {
                        finalImage.Dispose();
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
                    $"Error en preprocesamiento de imagen iOS/MacCatalyst: {ex.Message}",
                    "APPLE_PREPROCESS_ERROR",
                    ex);
            }
        }, cancellationToken);
    }
}
#endif
