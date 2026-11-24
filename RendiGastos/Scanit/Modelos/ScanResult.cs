namespace RendiGastos.Scanit.Modelos;

/// <summary>
/// Origen de captura del documento o imagen escaneada.
/// </summary>
public enum ScanSource
{
    /// <summary>
    /// Escáner nativo de documentos con detección de bordes y recorte (ML Kit Document Scanner / VisionKit).
    /// </summary>
    DocumentScanner = 0,

    /// <summary>
    /// Fotografía tomada con la cámara del dispositivo.
    /// </summary>
    Camera = 1,

    /// <summary>
    /// Imagen seleccionada desde la galería de fotos.
    /// </summary>
    Gallery = 2,

    /// <summary>
    /// Archivo de imagen o documento PDF seleccionado desde el sistema de archivos.
    /// </summary>
    FilePicker = 3
}

/// <summary>
/// Opciones de preprocesamiento de imagen antes de ejecutar el motor de OCR.
/// </summary>
public sealed class ImagePreprocessingOptions
{
    /// <summary>
    /// Corrige automáticamente la orientación según los metadatos EXIF. Por defecto <c>true</c>.
    /// </summary>
    public bool FixExifOrientation { get; set; } = true;

    /// <summary>
    /// Convierte la imagen a escala de grises. Por defecto <c>false</c> para preservar el contraste de color
    /// (tintas azules/rojas y recuadros grises en boletas y facturas) que aprovechan los motores OCR modernos.
    /// </summary>
    public bool ConvertToGrayscale { get; set; } = false;

    /// <summary>
    /// Aplica ajuste suave de contraste. Por defecto <c>false</c> para no saturar fondos sombreados ni borrar trazos finos.
    /// </summary>
    public bool EnhanceContrast { get; set; } = false;

    /// <summary>
    /// Factor de ajuste de contraste cuando <see cref="EnhanceContrast"/> es <c>true</c>. Por defecto <c>1.08f</c>.
    /// </summary>
    public float ContrastFactor { get; set; } = 1.08f;

    /// <summary>
    /// Tamaño máximo permitido para el lado más largo de la imagen en píxeles. Por defecto <c>2200</c> px.
    /// </summary>
    public int MaxLongEdgePx { get; set; } = 2200;

    /// <summary>
    /// Intenta recortar bordes oscuros alrededor del documento. Por defecto <c>false</c> para evitar cortar encabezados o totales.
    /// </summary>
    public bool CropDocumentBorders { get; set; } = false;
}

/// <summary>
/// Representa el resultado de una operación de captura o selección de documento a través de <see cref="Interfaces.IDocumentScanner"/>.
/// </summary>
public sealed class ScanResult
{
    /// <summary>
    /// Indica si la captura y el preprocesamiento concluyeron con éxito.
    /// </summary>
    public bool IsSuccess { get; init; }

    /// <summary>
    /// Indica si el usuario canceló la captura o selección.
    /// </summary>
    public bool IsCancelled { get; init; }

    /// <summary>
    /// Origen desde el cual se obtuvo el documento.
    /// </summary>
    public ScanSource Source { get; init; }

    /// <summary>
    /// Ruta absoluta del archivo de imagen listo para OCR (preprocesado si aplica) almacenado localmente.
    /// </summary>
    public string? ProcessedImagePath { get; init; }

    /// <summary>
    /// Ruta absoluta del archivo original capturado o seleccionado.
    /// </summary>
    public string? OriginalFilePath { get; init; }

    /// <summary>
    /// Lista de rutas de páginas adicionales cuando se escanea un documento multipágina o PDF.
    /// </summary>
    public IReadOnlyList<string> PageImagePaths { get; init; } = [];

    /// <summary>
    /// Bytes de la imagen procesada lista para ser enviada al servicio de OCR.
    /// </summary>
    public byte[]? ImageBytes { get; init; }

    /// <summary>
    /// Tipo MIME del archivo (ej. <c>image/jpeg</c>, <c>image/png</c>, <c>application/pdf</c>).
    /// </summary>
    public string MimeType { get; init; } = "image/jpeg";

    /// <summary>
    /// Ancho final de la imagen procesada en píxeles.
    /// </summary>
    public int Width { get; init; }

    /// <summary>
    /// Alto final de la imagen procesada en píxeles.
    /// </summary>
    public int Height { get; init; }

    /// <summary>
    /// Mensaje de error detallado cuando <see cref="IsSuccess"/> es <c>false</c>.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Código de error cuando la operación falla (por ejemplo, <c>CAMERA_PERMISSION_DENIED</c>).
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Crea un <see cref="ScanResult"/> exitoso.
    /// </summary>
    public static ScanResult Success(
        ScanSource source,
        string processedImagePath,
        byte[]? imageBytes = null,
        string? originalFilePath = null,
        IReadOnlyList<string>? pageImagePaths = null,
        int width = 0,
        int height = 0,
        string mimeType = "image/jpeg") => new()
    {
        IsSuccess = true,
        Source = source,
        ProcessedImagePath = processedImagePath,
        OriginalFilePath = originalFilePath ?? processedImagePath,
        PageImagePaths = pageImagePaths ?? [processedImagePath],
        ImageBytes = imageBytes,
        Width = width,
        Height = height,
        MimeType = mimeType
    };

    /// <summary>
    /// Crea un <see cref="ScanResult"/> cancelado por el usuario.
    /// </summary>
    public static ScanResult Cancelled(ScanSource source = ScanSource.DocumentScanner) => new()
    {
        IsSuccess = false,
        IsCancelled = true,
        Source = source,
        ErrorCode = "CANCELLED",
        ErrorMessage = "La captura del documento fue cancelada por el usuario."
    };

    /// <summary>
    /// Crea un <see cref="ScanResult"/> con error.
    /// </summary>
    public static ScanResult Failure(string errorMessage, string? errorCode = null, ScanSource source = ScanSource.DocumentScanner) => new()
    {
        IsSuccess = false,
        IsCancelled = false,
        Source = source,
        ErrorCode = errorCode ?? "SCAN_ERROR",
        ErrorMessage = errorMessage
    };
}
