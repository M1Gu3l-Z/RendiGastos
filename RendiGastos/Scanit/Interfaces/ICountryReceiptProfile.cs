using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Interfaces;

/// <summary>
/// Define las reglas fiscales, patrones de expresiones regulares, monedas e impuestos
/// específicos de un país para la extracción de datos en <see cref="IReceiptParser"/>.
/// </summary>
public interface ICountryReceiptProfile
{
    /// <summary>
    /// Código ISO 3166-1 alfa-2 del país (ej. <c>PE</c> para Perú, <c>CL</c> para Chile).
    /// </summary>
    string CountryCode { get; }

    /// <summary>
    /// Nombre legible del país (ej. <c>Perú</c>, <c>Chile</c>).
    /// </summary>
    string CountryName { get; }

    /// <summary>
    /// Nombre del identificador tributario en el país (ej. <c>RUC</c> en Perú, <c>RUT</c> en Chile).
    /// </summary>
    string TaxIdLabel { get; }

    /// <summary>
    /// Nombre del impuesto al valor agregado en el país (ej. <c>IGV</c> en Perú, <c>IVA</c> en Chile).
    /// </summary>
    string TaxLabel { get; }

    /// <summary>
    /// Tasa de impuesto estándar por defecto (ej. <c>0.18m</c> para Perú, <c>0.19m</c> para Chile).
    /// </summary>
    decimal DefaultTaxRate { get; }

    /// <summary>
    /// Código ISO de moneda principal por defecto (ej. <c>PEN</c>, <c>CLP</c>).
    /// </summary>
    string DefaultCurrency { get; }

    /// <summary>
    /// Símbolo de moneda principal por defecto (ej. <c>S/</c>, <c>$</c>).
    /// </summary>
    string DefaultCurrencySymbol { get; }

    /// <summary>
    /// Valida el formato y dígito verificador (algoritmo módulo 11) del identificador tributario (RUC/RUT).
    /// </summary>
    /// <param name="rawTaxId">Texto del RUC o RUT extraído.</param>
    /// <param name="normalizedTaxId">Valor normalizado resultante si es válido.</param>
    /// <returns><c>true</c> si el formato y dígito verificador son válidos.</returns>
    bool ValidateTaxId(string? rawTaxId, out string normalizedTaxId);

    /// <summary>
    /// Detecta el tipo de comprobante a partir del texto completo y las líneas reconocidas.
    /// </summary>
    /// <param name="fullText">Texto completo del OCR.</param>
    /// <param name="lines">Líneas individuales del OCR.</param>
    /// <param name="confidence">Puntaje de confianza estimado (<c>0.0</c> a <c>1.0</c>).</param>
    /// <returns>Tipo de documento detectado.</returns>
    ReceiptDocumentType DetectDocumentType(string fullText, IReadOnlyList<string> lines, out double confidence);

    /// <summary>
    /// Extrae el identificador tributario (RUC/RUT) del emisor desde el texto OCR.
    /// </summary>
    /// <param name="fullText">Texto completo del OCR.</param>
    /// <param name="lines">Líneas individuales del OCR.</param>
    /// <param name="confidence">Puntaje de confianza estimado (<c>0.0</c> a <c>1.0</c>).</param>
    /// <returns>Identificador tributario normalizado o <c>null</c> si no se encontró.</returns>
    string? ExtractEmitterTaxId(string fullText, IReadOnlyList<string> lines, out double confidence);

    /// <summary>
    /// Extrae la serie y número correlativo del comprobante (ej. <c>F001-00001234</c>, <c>B001-123</c>).
    /// </summary>
    /// <param name="fullText">Texto completo del OCR.</param>
    /// <param name="lines">Líneas individuales del OCR.</param>
    /// <param name="documentType">Tipo de comprobante previamente detectado.</param>
    /// <param name="series">Serie extraída.</param>
    /// <param name="correlativeNumber">Número correlativo extraído.</param>
    /// <param name="confidence">Puntaje de confianza estimado (<c>0.0</c> a <c>1.0</c>).</param>
    /// <returns>Serie y número combinados en formato <c>SERIE-NUMERO</c>, o <c>null</c>.</returns>
    string? ExtractSeriesAndNumber(
        string fullText,
        IReadOnlyList<string> lines,
        ReceiptDocumentType documentType,
        out string? series,
        out string? correlativeNumber,
        out double confidence);
}
