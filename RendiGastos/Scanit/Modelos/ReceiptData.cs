namespace RendiGastos.Scanit.Modelos;

/// <summary>
/// Tipos de documentos o comprobantes de pago soportados.
/// </summary>
public enum ReceiptDocumentType
{
    /// <summary>
    /// Tipo de comprobante no identificado.
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// Boleta de venta electrónica o física.
    /// </summary>
    Boleta = 1,

    /// <summary>
    /// Factura electrónica o física.
    /// </summary>
    Factura = 2,

    /// <summary>
    /// Nota de crédito electrónica o física.
    /// </summary>
    NotaDeCredito = 3,

    /// <summary>
    /// Ticket de máquina registradora o recibo simple.
    /// </summary>
    Ticket = 4,

    /// <summary>
    /// Recibo por honorarios electrónico o físico (SUNAT Catálogo N.° 01 código 02).
    /// </summary>
    ReciboPorHonorarios = 5
}

/// <summary>
/// Nombres constantes de los campos extraídos de un comprobante, utilizados para
/// registrar el puntaje de confianza y marcar campos dudosos para revisión manual.
/// </summary>
public static class ReceiptFieldNames
{
    /// <summary>Campo de tipo de documento (Boleta, Factura, etc.).</summary>
    public const string DocumentType = nameof(ReceiptData.DocumentType);

    /// <summary>Campo de identificación tributaria del emisor (RUC / RUT).</summary>
    public const string EmitterTaxId = nameof(ReceiptData.EmitterTaxId);

    /// <summary>Campo de razón social o nombre comercial del emisor.</summary>
    public const string EmitterName = nameof(ReceiptData.EmitterName);

    /// <summary>Campo de serie y número correlativo (ej. F001-00001234).</summary>
    public const string SeriesAndNumber = nameof(ReceiptData.SeriesAndNumber);

    /// <summary>Campo de fecha de emisión del comprobante.</summary>
    public const string IssueDate = nameof(ReceiptData.IssueDate);

    /// <summary>Campo de moneda (PEN, USD, CLP, etc.).</summary>
    public const string Currency = nameof(ReceiptData.Currency);

    /// <summary>Campo de subtotal / operación gravada / monto neto.</summary>
    public const string Subtotal = nameof(ReceiptData.Subtotal);

    /// <summary>Campo de impuesto (IGV / IVA).</summary>
    public const string TaxAmount = nameof(ReceiptData.TaxAmount);

    /// <summary>Campo de importe total del comprobante.</summary>
    public const string Total = nameof(ReceiptData.Total);

    /// <summary>Campo de lista de ítems del comprobante.</summary>
    public const string Items = nameof(ReceiptData.Items);
}

/// <summary>
/// Criterios de búsqueda y filtrado para consultar comprobantes almacenados en <c>IReceiptRepository</c>.
/// </summary>
public sealed class ReceiptFilter
{
    /// <summary>
    /// Texto libre a buscar en razón social, RUC/RUT, serie-número o texto OCR.
    /// </summary>
    public string? SearchText { get; set; }

    /// <summary>
    /// Filtra por tipo de comprobante específico, o <c>null</c> para todos.
    /// </summary>
    public ReceiptDocumentType? DocumentType { get; set; }

    /// <summary>
    /// Fecha de emisión mínima (inclusive).
    /// </summary>
    public DateTime? FromDate { get; set; }

    /// <summary>
    /// Fecha de emisión máxima (inclusive).
    /// </summary>
    public DateTime? ToDate { get; set; }

    /// <summary>
    /// Monto total mínimo (inclusive).
    /// </summary>
    public decimal? MinTotal { get; set; }

    /// <summary>
    /// Monto total máximo (inclusive).
    /// </summary>
    public decimal? MaxTotal { get; set; }

    /// <summary>
    /// Código de moneda opcional (ej. <c>PEN</c>, <c>USD</c>).
    /// </summary>
    public string? Currency { get; set; }
}

/// <summary>
/// Representa los datos estructurados extraídos de una boleta, factura, nota de crédito o ticket.
/// </summary>
public sealed class ReceiptData
{
    /// <summary>
    /// Identificador único local del comprobante (clave primaria en base de datos).
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// Tipo de documento detectado (Boleta, Factura, Nota de crédito, Ticket).
    /// </summary>
    public ReceiptDocumentType DocumentType { get; set; } = ReceiptDocumentType.Unknown;

    /// <summary>
    /// Número de identificación tributaria del emisor (RUC en Perú, RUT en Chile).
    /// </summary>
    public string? EmitterTaxId { get; set; }

    /// <summary>
    /// Razón social o nombre comercial del emisor.
    /// </summary>
    public string? EmitterName { get; set; }

    /// <summary>
    /// Serie del comprobante (ej. <c>F001</c>, <c>B001</c>, <c>EB01</c>).
    /// </summary>
    public string? Series { get; set; }

    /// <summary>
    /// Número correlativo del comprobante (ej. <c>00001234</c>, <c>123</c>).
    /// </summary>
    public string? CorrelativeNumber { get; set; }

    /// <summary>
    /// Serie y número normalizados (ej. <c>F001-00001234</c>, <c>B001-123</c>).
    /// </summary>
    public string? SeriesAndNumber { get; set; }

    /// <summary>
    /// Fecha de emisión del comprobante.
    /// </summary>
    public DateTime? IssueDate { get; set; }

    /// <summary>
    /// Código o símbolo normalizado de la moneda (ej. <c>PEN</c>, <c>USD</c>, <c>CLP</c>).
    /// </summary>
    public string Currency { get; set; } = "PEN";

    /// <summary>
    /// Símbolo de moneda detectado originalmente (ej. <c>S/</c>, <c>US$</c>, <c>$</c>).
    /// </summary>
    public string CurrencySymbol { get; set; } = "S/";

    /// <summary>
    /// Subtotal / Operación gravada / Monto neto antes de impuestos.
    /// </summary>
    public decimal? Subtotal { get; set; }

    /// <summary>
    /// Monto del impuesto al valor agregado (IGV 18% en Perú / IVA 19% en Chile).
    /// </summary>
    public decimal? TaxAmount { get; set; }

    /// <summary>
    /// Tasa de impuesto aplicada en porcentaje (por ejemplo, <c>0.18m</c> para 18%).
    /// </summary>
    public decimal TaxRate { get; set; } = 0.18m;

    /// <summary>
    /// Importe total a pagar del comprobante.
    /// </summary>
    public decimal? Total { get; set; }

    /// <summary>
    /// Código ISO del perfil de país utilizado en la extracción (ej. <c>PE</c>, <c>CL</c>).
    /// </summary>
    public string CountryCode { get; set; } = "PE";

    /// <summary>
    /// Ruta local de la imagen del comprobante escaneado.
    /// </summary>
    public string? ImagePath { get; set; }

    /// <summary>
    /// Texto crudo completo devuelto por el motor de OCR.
    /// </summary>
    public string RawOcrText { get; set; } = string.Empty;

    /// <summary>
    /// Representación del texto OCR reconstruida respetando la disposición espacial (columnas y bloques) del comprobante.
    /// </summary>
    public string SpatialOcrText { get; set; } = string.Empty;

    /// <summary>
    /// Fecha y hora UTC o local en que se registró el comprobante.
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// Fecha y hora de última modificación o revisión manual.
    /// </summary>
    public DateTime? UpdatedAt { get; set; }

    /// <summary>
    /// Indica si el comprobante ya fue revisado y confirmado manualmente por el usuario.
    /// </summary>
    public bool IsVerifiedByUser { get; set; }

    /// <summary>
    /// Lista de ítems o líneas de detalle extraídas del comprobante.
    /// </summary>
    public List<ReceiptItem> Items { get; set; } = [];

    /// <summary>
    /// Diccionario con el puntaje de confianza por cada campo (<c>0.0</c> a <c>1.0</c>).
    /// Las claves corresponden a las constantes de <see cref="ReceiptFieldNames"/>.
    /// </summary>
    public Dictionary<string, double> FieldConfidences { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Conjunto de nombres de campos cuyo puntaje de confianza está por debajo del umbral
    /// o presentan inconsistencias matemáticas/estructurales y requieren revisión manual.
    /// </summary>
    public HashSet<string> DoubtfulFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Notas o advertencias generadas durante la validación del comprobante.
    /// </summary>
    public List<string> ValidationWarnings { get; set; } = [];

    /// <summary>
    /// Puntaje de confianza promedio ponderado de todos los campos principales extraídos.
    /// </summary>
    public double OverallConfidence { get; set; }

    /// <summary>
    /// Indica si algún campo del comprobante ha sido marcado como dudoso para revisión manual.
    /// </summary>
    public bool RequiresManualReview => DoubtfulFields.Count > 0;

    /// <summary>
    /// Obtiene el puntaje de confianza de un campo específico (<c>0.0</c> si no existe).
    /// </summary>
    /// <param name="fieldName">Nombre del campo según <see cref="ReceiptFieldNames"/>.</param>
    /// <returns>Valor entre <c>0.0</c> y <c>1.0</c>.</returns>
    public double GetFieldConfidence(string fieldName) =>
        FieldConfidences.TryGetValue(fieldName, out var score) ? score : 0.0;

    /// <summary>
    /// Determina si un campo específico está marcado como dudoso para revisión manual.
    /// </summary>
    /// <param name="fieldName">Nombre del campo según <see cref="ReceiptFieldNames"/>.</param>
    /// <returns><c>true</c> si el campo es dudoso; de lo contrario, <c>false</c>.</returns>
    public bool IsFieldDoubtful(string fieldName) =>
        DoubtfulFields.Contains(fieldName);
}
