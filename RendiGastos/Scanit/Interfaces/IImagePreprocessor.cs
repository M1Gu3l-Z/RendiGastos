using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Interfaces;

/// <summary>
/// Servicio de preprocesamiento de imágenes antes de ejecutar el reconocimiento óptico de caracteres (OCR):
/// corrección de orientación EXIF, conversión a escala de grises, aumento de contraste,
/// redimensionado (máx. ~2000 px del lado largo) y recorte de bordes.
/// </summary>
public interface IImagePreprocessor
{
    /// <summary>
    /// Preprocesa un archivo de imagen en disco y devuelve la ruta e información de la imagen optimizada.
    /// </summary>
    /// <param name="inputFilePath">Ruta absoluta de la imagen de entrada.</param>
    /// <param name="options">Opciones de preprocesamiento; si es <c>null</c>, usa las opciones por defecto.</param>
    /// <param name="cancellationToken">Token de cancelación.</param>
    /// <returns>Resultado tipado con los datos de la imagen preprocesada.</returns>
    Task<OperationResult<ScanResult>> PreprocessFileAsync(
        string inputFilePath,
        ImagePreprocessingOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Preprocesa un arreglo de bytes de imagen y devuelve los bytes optimizados para OCR.
    /// </summary>
    /// <param name="imageBytes">Bytes de la imagen original.</param>
    /// <param name="options">Opciones de preprocesamiento; si es <c>null</c>, usa las opciones por defecto.</param>
    /// <param name="cancellationToken">Token de cancelación.</param>
    /// <returns>Resultado tipado con los bytes de la imagen preprocesada.</returns>
    Task<OperationResult<byte[]>> PreprocessBytesAsync(
        byte[] imageBytes,
        ImagePreprocessingOptions? options = null,
        CancellationToken cancellationToken = default);
}
