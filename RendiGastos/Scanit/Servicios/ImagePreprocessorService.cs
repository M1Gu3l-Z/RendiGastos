using RendiGastos.Scanit.Configuracion;
using RendiGastos.Scanit.Interfaces;
using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Servicios;

/// <summary>
/// Implementación multiplataforma del servicio de preprocesamiento de imágenes (<see cref="IImagePreprocessor"/>).
/// Corrige orientación EXIF, convierte a escala de grises, incrementa contraste, recorta bordes y redimensiona hasta ~2000 px.
/// </summary>
public partial class ImagePreprocessorService : IImagePreprocessor
{
    private readonly OcrScannerOptions _options;

    /// <summary>
    /// Inicializa una nueva instancia de <see cref="ImagePreprocessorService"/>.
    /// </summary>
    /// <param name="options">Opciones globales configuradas para el módulo.</param>
    public ImagePreprocessorService(OcrScannerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <inheritdoc />
    public virtual async Task<OperationResult<ScanResult>> PreprocessFileAsync(
        string inputFilePath,
        ImagePreprocessingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(inputFilePath) || !File.Exists(inputFilePath))
            {
                return OperationResult<ScanResult>.Failure(
                    "El archivo de imagen especificado no existe o la ruta es inválida.",
                    "FILE_NOT_FOUND");
            }

            var rawBytes = await File.ReadAllBytesAsync(inputFilePath, cancellationToken).ConfigureAwait(false);
            var effectiveOptions = options ?? _options.Preprocessing;

            var processedBytesResult = await PreprocessBytesAsync(rawBytes, effectiveOptions, cancellationToken).ConfigureAwait(false);
            if (!processedBytesResult.IsSuccess || processedBytesResult.Value is null)
            {
                return OperationResult<ScanResult>.Failure(
                    processedBytesResult.ErrorMessage ?? "No se pudo preprocesar la imagen.",
                    processedBytesResult.ErrorCode);
            }

            var outputDir = Path.Combine(FileSystem.CacheDirectory, "scanit_preprocessed");
            Directory.CreateDirectory(outputDir);
            var outputFilePath = Path.Combine(outputDir, $"scan_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}.jpg");

            await File.WriteAllBytesAsync(outputFilePath, processedBytesResult.Value, cancellationToken).ConfigureAwait(false);

            var (width, height) = TryReadJpegOrPngDimensions(processedBytesResult.Value);

            var scanResult = ScanResult.Success(
                ScanSource.FilePicker,
                outputFilePath,
                processedBytesResult.Value,
                inputFilePath,
                [outputFilePath],
                width,
                height,
                "image/jpeg");

            return OperationResult<ScanResult>.Success(scanResult);
        }
        catch (OperationCanceledException)
        {
            return OperationResult<ScanResult>.Cancelled();
        }
        catch (Exception ex)
        {
            return OperationResult<ScanResult>.Failure(
                $"Error al preprocesar el archivo de imagen: {ex.Message}",
                "PREPROCESS_FILE_ERROR",
                ex);
        }
    }

    /// <inheritdoc />
    public virtual Task<OperationResult<byte[]>> PreprocessBytesAsync(
        byte[] imageBytes,
        ImagePreprocessingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (imageBytes is null || imageBytes.Length == 0)
            {
                return Task.FromResult(OperationResult<byte[]>.Failure(
                    "Los bytes de la imagen están vacíos.",
                    "EMPTY_IMAGE_BYTES"));
            }

            return PreprocessPlatformBytesAsync(imageBytes, options ?? _options.Preprocessing, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return Task.FromResult(OperationResult<byte[]>.Cancelled());
        }
        catch (Exception ex)
        {
            return Task.FromResult(OperationResult<byte[]>.Failure(
                $"Error durante el preprocesamiento de la imagen: {ex.Message}",
                "PREPROCESS_BYTES_ERROR",
                ex));
        }
    }

    /// <summary>
    /// Extrae de forma ligera las dimensiones (ancho y alto) de un arreglo de bytes JPEG o PNG.
    /// </summary>
    internal static (int Width, int Height) TryReadJpegOrPngDimensions(byte[] bytes)
    {
        try
        {
            if (bytes.Length > 24 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            {
                var w = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
                var h = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
                return (w, h);
            }

            if (bytes.Length > 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
            {
                var i = 2;
                while (i + 9 < bytes.Length)
                {
                    if (bytes[i] != 0xFF)
                    {
                        i++;
                        continue;
                    }

                    var marker = bytes[i + 1];
                    if (marker is 0xC0 or 0xC1 or 0xC2)
                    {
                        var h = (bytes[i + 5] << 8) | bytes[i + 6];
                        var w = (bytes[i + 7] << 8) | bytes[i + 8];
                        return (w, h);
                    }

                    if (marker is 0xD8 or 0xD9 or 0x00)
                    {
                        i += 2;
                        continue;
                    }

                    var segmentLength = (bytes[i + 2] << 8) | bytes[i + 3];
                    if (segmentLength < 2)
                    {
                        break;
                    }

                    i += 2 + segmentLength;
                }
            }
        }
        catch
        {
            // Ignorar si no es posible leer la cabecera
        }

        return (0, 0);
    }

#if !ANDROID && !WINDOWS && !IOS && !MACCATALYST
    /// <summary>
    /// Respaldo para el target net10.0 puro (pruebas unitarias).
    /// </summary>
    protected virtual Task<OperationResult<byte[]>> PreprocessPlatformBytesAsync(
        byte[] imageBytes,
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(OperationResult<byte[]>.Success(imageBytes));
    }
#endif
}
