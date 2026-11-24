using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Interfaces;

/// <summary>
/// Servicio multiplataforma para escanear documentos con la cámara (detección de bordes y recorte)
/// o seleccionar imágenes/PDFs desde la galería o el explorador de archivos, gestionando permisos.
/// </summary>
public interface IDocumentScanner
{
    /// <summary>
    /// Verifica y solicita los permisos necesarios de cámara y almacenamiento según el origen solicitado.
    /// </summary>
    /// <param name="source">Origen de captura que requiere permisos.</param>
    /// <param name="cancellationToken">Token de cancelación.</param>
    /// <returns>
    /// <see cref="OperationResult{T}"/> con <c>true</c> si los permisos fueron concedidos,
    /// o un mensaje claro para el usuario si fueron denegados.
    /// </returns>
    Task<OperationResult<bool>> EnsurePermissionsAsync(
        ScanSource source,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Inicia el escáner de documentos con cámara (usando recorte y detección de bordes nativos
    /// cuando la plataforma lo soporta, o captura de cámara con preprocesamiento como respaldo).
    /// </summary>
    /// <param name="preprocessingOptions">Opciones de preprocesamiento de imagen opcionales.</param>
    /// <param name="cancellationToken">Token de cancelación.</param>
    /// <returns>Resultado del escaneo en un <see cref="ScanResult"/>.</returns>
    Task<ScanResult> ScanFromCameraAsync(
        ImagePreprocessingOptions? preprocessingOptions = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Permite al usuario elegir una imagen desde la galería del dispositivo y la preprocesa para OCR.
    /// </summary>
    /// <param name="preprocessingOptions">Opciones de preprocesamiento de imagen opcionales.</param>
    /// <param name="cancellationToken">Token de cancelación.</param>
    /// <returns>Resultado de la selección y preprocesamiento en un <see cref="ScanResult"/>.</returns>
    Task<ScanResult> PickFromGalleryAsync(
        ImagePreprocessingOptions? preprocessingOptions = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Permite al usuario elegir una imagen o documento PDF desde el selector de archivos del sistema.
    /// </summary>
    /// <param name="preprocessingOptions">Opciones de preprocesamiento de imagen opcionales.</param>
    /// <param name="cancellationToken">Token de cancelación.</param>
    /// <returns>Resultado de la selección en un <see cref="ScanResult"/>.</returns>
    Task<ScanResult> PickFileAsync(
        ImagePreprocessingOptions? preprocessingOptions = null,
        CancellationToken cancellationToken = default);
}
