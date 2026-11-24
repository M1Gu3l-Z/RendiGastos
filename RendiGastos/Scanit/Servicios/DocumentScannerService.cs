using RendiGastos.Scanit.Configuracion;
using RendiGastos.Scanit.Interfaces;
using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Servicios;

/// <summary>
/// Implementación multiplataforma de <see cref="IDocumentScanner"/> para captura con cámara,
/// galería y selector de archivos con gestión de permisos, renderizado nativo de PDF y preprocesamiento integrado.
/// </summary>
public partial class DocumentScannerService : IDocumentScanner
{
    private readonly OcrScannerOptions _options;
    private readonly IImagePreprocessor _imagePreprocessor;

    /// <summary>
    /// Inicializa una nueva instancia de <see cref="DocumentScannerService"/>.
    /// </summary>
    /// <param name="options">Opciones de configuración del escáner.</param>
    /// <param name="imagePreprocessor">Servicio de preprocesamiento de imágenes.</param>
    public DocumentScannerService(OcrScannerOptions options, IImagePreprocessor imagePreprocessor)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _imagePreprocessor = imagePreprocessor ?? throw new ArgumentNullException(nameof(imagePreprocessor));
    }

    /// <inheritdoc />
    public virtual async Task<OperationResult<bool>> EnsurePermissionsAsync(
        ScanSource source,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (source is ScanSource.DocumentScanner or ScanSource.Camera)
            {
                var status = await MainThread.InvokeOnMainThreadAsync(
                    Permissions.CheckStatusAsync<Permissions.Camera>).ConfigureAwait(false);

                if (status != PermissionStatus.Granted)
                {
                    status = await MainThread.InvokeOnMainThreadAsync(
                        Permissions.RequestAsync<Permissions.Camera>).ConfigureAwait(false);
                }

                if (status != PermissionStatus.Granted)
                {
                    return OperationResult<bool>.Failure(
                        "Permiso de cámara denegado. Para escanear boletas y facturas con la cámara, habilita el permiso de Cámara en la configuración de la aplicación.",
                        "CAMERA_PERMISSION_DENIED");
                }
            }
            else if (source == ScanSource.Gallery)
            {
                var status = await MainThread.InvokeOnMainThreadAsync(
                    Permissions.CheckStatusAsync<Permissions.Photos>).ConfigureAwait(false);

                if (status != PermissionStatus.Granted && status != PermissionStatus.Limited)
                {
                    status = await MainThread.InvokeOnMainThreadAsync(
                        Permissions.RequestAsync<Permissions.Photos>).ConfigureAwait(false);
                }

                if (status != PermissionStatus.Granted && status != PermissionStatus.Limited)
                {
                    return OperationResult<bool>.Failure(
                        "Permiso de galería/almacenamiento denegado. Habilita el acceso a fotos y medios en la configuración del dispositivo para elegir comprobantes de la galería.",
                        "STORAGE_PERMISSION_DENIED");
                }
            }

            return OperationResult<bool>.Success(true);
        }
        catch (OperationCanceledException)
        {
            return OperationResult<bool>.Cancelled();
        }
        catch (Exception ex)
        {
            return OperationResult<bool>.Failure(
                $"No se pudieron verificar los permisos solicitados: {ex.Message}",
                "PERMISSION_CHECK_ERROR",
                ex);
        }
    }

    /// <inheritdoc />
    public virtual async Task<ScanResult> ScanFromCameraAsync(
        ImagePreprocessingOptions? preprocessingOptions = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var permission = await EnsurePermissionsAsync(ScanSource.DocumentScanner, cancellationToken).ConfigureAwait(false);
            if (!permission.IsSuccess)
            {
                return ScanResult.Failure(
                    permission.ErrorMessage ?? "Permiso de cámara denegado.",
                    permission.ErrorCode,
                    ScanSource.DocumentScanner);
            }

            return await ScanFromPlatformCameraAsync(preprocessingOptions ?? _options.Preprocessing, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ScanResult.Cancelled(ScanSource.DocumentScanner);
        }
        catch (Exception ex)
        {
            return ScanResult.Failure(
                $"Error al escanear desde la cámara: {ex.Message}",
                "CAMERA_SCAN_ERROR",
                ScanSource.DocumentScanner);
        }
    }

    /// <inheritdoc />
    public virtual async Task<ScanResult> PickFromGalleryAsync(
        ImagePreprocessingOptions? preprocessingOptions = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var permission = await EnsurePermissionsAsync(ScanSource.Gallery, cancellationToken).ConfigureAwait(false);
            if (!permission.IsSuccess)
            {
                return ScanResult.Failure(
                    permission.ErrorMessage ?? "Permiso de galería denegado.",
                    permission.ErrorCode,
                    ScanSource.Gallery);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var photos = await MainThread.InvokeOnMainThreadAsync(
                () => MediaPicker.Default.PickPhotosAsync(new MediaPickerOptions
                {
                    Title = "Selecciona la foto del comprobante",
                    SelectionLimit = 1
                })).ConfigureAwait(false);

            var photo = photos?.FirstOrDefault();
            if (photo is null)
            {
                return ScanResult.Cancelled(ScanSource.Gallery);
            }

            return await ProcessPickedFileResultAsync(
                photo,
                ScanSource.Gallery,
                preprocessingOptions ?? _options.Preprocessing,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ScanResult.Cancelled(ScanSource.Gallery);
        }
        catch (Exception ex)
        {
            return ScanResult.Failure(
                $"Error al seleccionar imagen de la galería: {ex.Message}",
                "GALLERY_PICK_ERROR",
                ScanSource.Gallery);
        }
    }

    /// <inheritdoc />
    public virtual async Task<ScanResult> PickFileAsync(
        ImagePreprocessingOptions? preprocessingOptions = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var customFileType = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
            {
                { DevicePlatform.Android, ["image/*", "application/pdf"] },
                { DevicePlatform.iOS, ["public.image", "com.adobe.pdf"] },
                { DevicePlatform.MacCatalyst, ["public.image", "com.adobe.pdf"] },
                { DevicePlatform.WinUI, [".jpg", ".jpeg", ".png", ".bmp", ".webp", ".pdf"] }
            });

            var fileResult = await MainThread.InvokeOnMainThreadAsync(
                () => FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = "Selecciona una imagen o PDF del comprobante",
                    FileTypes = customFileType
                })).ConfigureAwait(false);

            if (fileResult is null)
            {
                return ScanResult.Cancelled(ScanSource.FilePicker);
            }

            return await ProcessPickedFileResultAsync(
                fileResult,
                ScanSource.FilePicker,
                preprocessingOptions ?? _options.Preprocessing,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ScanResult.Cancelled(ScanSource.FilePicker);
        }
        catch (Exception ex)
        {
            return ScanResult.Failure(
                $"Error al seleccionar el archivo: {ex.Message}",
                "FILE_PICK_ERROR",
                ScanSource.FilePicker);
        }
    }

    /// <summary>
    /// Procesa un <see cref="FileResult"/> obtenido de cámara, galería o selector de archivos (incluyendo PDFs).
    /// </summary>
    protected async Task<ScanResult> ProcessPickedFileResultAsync(
        FileResult fileResult,
        ScanSource source,
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken)
    {
        await using var stream = await fileResult.OpenReadAsync().ConfigureAwait(false);
        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream, cancellationToken).ConfigureAwait(false);
        var rawBytes = memoryStream.ToArray();

        var outputDir = Path.Combine(FileSystem.CacheDirectory, "scanit_captures");
        Directory.CreateDirectory(outputDir);
        var extension = Path.GetExtension(fileResult.FileName);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = ".jpg";
        }

        var localOriginalPath = Path.Combine(outputDir, $"orig_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}{extension}");
        await File.WriteAllBytesAsync(localOriginalPath, rawBytes, cancellationToken).ConfigureAwait(false);

        // Si el archivo es un PDF, renderizamos la primera página a imagen antes del preprocesamiento OCR
        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || IsPdfBytes(rawBytes))
        {
            var pdfPageBytes = await RenderPdfFirstPageAsync(localOriginalPath, rawBytes, options.MaxLongEdgePx, cancellationToken).ConfigureAwait(false);
            if (pdfPageBytes is { Length: > 0 })
            {
                var pdfImagePath = Path.ChangeExtension(localOriginalPath, ".page1.jpg");
                await File.WriteAllBytesAsync(pdfImagePath, pdfPageBytes, cancellationToken).ConfigureAwait(false);
                localOriginalPath = pdfImagePath;
                rawBytes = pdfPageBytes;
            }
            else
            {
                return ScanResult.Failure(
                    "No se pudo renderizar el documento PDF seleccionado como imagen para el OCR.",
                    "PDF_RENDER_ERROR",
                    source);
            }
        }

        var preprocessed = await _imagePreprocessor.PreprocessFileAsync(localOriginalPath, options, cancellationToken).ConfigureAwait(false);
        if (!preprocessed.IsSuccess || preprocessed.Value is null)
        {
            return ScanResult.Success(source, localOriginalPath, rawBytes, localOriginalPath);
        }

        return ScanResult.Success(
            source,
            preprocessed.Value.ProcessedImagePath ?? localOriginalPath,
            preprocessed.Value.ImageBytes ?? rawBytes,
            localOriginalPath,
            preprocessed.Value.PageImagePaths,
            preprocessed.Value.Width,
            preprocessed.Value.Height,
            preprocessed.Value.MimeType);
    }

    /// <summary>
    /// Captura una foto usando <see cref="MediaPicker"/> como respaldo cuando el escáner nativo de bordes no está disponible.
    /// </summary>
    protected async Task<ScanResult> CaptureWithMediaPickerFallbackAsync(
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken)
    {
        if (!MediaPicker.Default.IsCaptureSupported)
        {
            return ScanResult.Failure(
                "La captura con cámara no está disponible en este dispositivo. Por favor elige una imagen de la galería o un archivo.",
                "CAMERA_NOT_SUPPORTED",
                ScanSource.Camera);
        }

        var photo = await MainThread.InvokeOnMainThreadAsync(
            () => MediaPicker.Default.CapturePhotoAsync(new MediaPickerOptions
            {
                Title = "Capturar comprobante"
            })).ConfigureAwait(false);

        if (photo is null)
        {
            return ScanResult.Cancelled(ScanSource.Camera);
        }

        return await ProcessPickedFileResultAsync(photo, ScanSource.Camera, options, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsPdfBytes(byte[] bytes) =>
        bytes.Length >= 4 &&
        bytes[0] == (byte)'%' &&
        bytes[1] == (byte)'P' &&
        bytes[2] == (byte)'D' &&
        bytes[3] == (byte)'F';

#if !ANDROID && !WINDOWS && !IOS && !MACCATALYST
    /// <summary>
    /// Respaldo para el target net10.0 puro (pruebas unitarias).
    /// </summary>
    protected virtual Task<ScanResult> ScanFromPlatformCameraAsync(
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken) =>
        CaptureWithMediaPickerFallbackAsync(options, cancellationToken);

    /// <summary>
    /// Respaldo de renderizado PDF para el target net10.0 puro.
    /// </summary>
    protected virtual Task<byte[]?> RenderPdfFirstPageAsync(
        string pdfFilePath,
        byte[] pdfBytes,
        int maxLongEdgePx,
        CancellationToken cancellationToken) =>
        Task.FromResult<byte[]?>(null);
#endif
}
