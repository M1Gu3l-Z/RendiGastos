using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Interfaces;

/// <summary>
/// Servicio de reconocimiento óptico de caracteres (OCR) 100% nativo y local (on-device).
/// Utiliza Google ML Kit v2 en Android, Apple Vision en iOS/MacCatalyst y Windows.Media.Ocr en Windows.
/// </summary>
public interface IOcrService
{
    /// <summary>
    /// Nombre descriptivo del motor de OCR nativo activo en la plataforma actual.
    /// </summary>
    string EngineName { get; }

    /// <summary>
    /// Ejecuta el reconocimiento de texto a partir de la ruta de un archivo de imagen local.
    /// </summary>
    /// <param name="imagePath">Ruta absoluta del archivo de imagen.</param>
    /// <param name="preprocess">Indica si se debe preprocesar la imagen antes del OCR.</param>
    /// <param name="cancellationToken">Token de cancelación.</param>
    /// <returns>Resultado estructurado <see cref="OcrResult"/> con texto, líneas, bloques y confianza.</returns>
    Task<OcrResult> RecognizeFromFileAsync(
        string imagePath,
        bool preprocess = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ejecuta el reconocimiento de texto a partir de los bytes de una imagen en memoria.
    /// </summary>
    /// <param name="imageBytes">Arreglo de bytes de la imagen.</param>
    /// <param name="preprocess">Indica si se debe preprocesar la imagen antes del OCR.</param>
    /// <param name="cancellationToken">Token de cancelación.</param>
    /// <returns>Resultado estructurado <see cref="OcrResult"/> con texto, líneas, bloques y confianza.</returns>
    Task<OcrResult> RecognizeFromBytesAsync(
        byte[] imageBytes,
        bool preprocess = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ejecuta el reconocimiento de texto a partir de un flujo (<see cref="Stream"/>) de imagen.
    /// </summary>
    /// <param name="imageStream">Flujo de lectura con la imagen.</param>
    /// <param name="preprocess">Indica si se debe preprocesar la imagen antes del OCR.</param>
    /// <param name="cancellationToken">Token de cancelación.</param>
    /// <returns>Resultado estructurado <see cref="OcrResult"/> con texto, líneas, bloques y confianza.</returns>
    Task<OcrResult> RecognizeFromStreamAsync(
        Stream imageStream,
        bool preprocess = true,
        CancellationToken cancellationToken = default);
}
