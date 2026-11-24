using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Interfaces;

/// <summary>
/// Analizador (parser) inteligente de comprobantes de pago a partir de resultados de OCR o texto crudo.
/// Extrae campos clave, ítems, calcula confianza por campo y marca campos dudosos para revisión manual.
/// </summary>
public interface IReceiptParser
{
    /// <summary>
    /// Perfil de país activo por defecto (por ejemplo, <c>PeruProfile</c>).
    /// </summary>
    ICountryReceiptProfile DefaultProfile { get; }

    /// <summary>
    /// Obtiene todos los perfiles de país registrados (ej. <c>PE</c>, <c>CL</c>).
    /// </summary>
    IReadOnlyDictionary<string, ICountryReceiptProfile> RegisteredProfiles { get; }

    /// <summary>
    /// Registra o reemplaza un perfil de país para extender el parser a otras jurisdicciones.
    /// </summary>
    /// <param name="profile">Instancia del perfil de país a registrar.</param>
    void RegisterProfile(ICountryReceiptProfile profile);

    /// <summary>
    /// Analiza un <see cref="OcrResult"/> y extrae los datos estructurados del comprobante.
    /// </summary>
    /// <param name="ocrResult">Resultado estructurado del motor de OCR.</param>
    /// <param name="countryCode">Código ISO de país opcional (ej. <c>PE</c>, <c>CL</c>). Si es <c>null</c>, usa el perfil por defecto.</param>
    /// <param name="cancellationToken">Token de cancelación.</param>
    /// <returns>Datos extraídos del comprobante con puntajes de confianza por campo.</returns>
    Task<ReceiptData> ParseAsync(
        OcrResult ocrResult,
        string? countryCode = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Analiza directamente una cadena de texto OCR crudo y extrae los datos estructurados del comprobante.
    /// </summary>
    /// <param name="rawOcrText">Texto crudo reconocido por OCR.</param>
    /// <param name="countryCode">Código ISO de país opcional (ej. <c>PE</c>, <c>CL</c>). Si es <c>null</c>, usa el perfil por defecto.</param>
    /// <param name="cancellationToken">Token de cancelación.</param>
    /// <returns>Datos extraídos del comprobante con puntajes de confianza por campo.</returns>
    Task<ReceiptData> ParseTextAsync(
        string rawOcrText,
        string? countryCode = null,
        CancellationToken cancellationToken = default);
}
