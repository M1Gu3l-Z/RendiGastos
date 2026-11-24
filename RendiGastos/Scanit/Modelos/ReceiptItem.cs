namespace RendiGastos.Scanit.Modelos;

/// <summary>
/// Representa un ítem o línea de detalle extraída de un comprobante de pago.
/// </summary>
public sealed class ReceiptItem
{
    /// <summary>
    /// Cantidad adquirida del producto o servicio. Por defecto <c>1</c>.
    /// </summary>
    public decimal Quantity { get; set; } = 1m;

    /// <summary>
    /// Unidad de medida opcional (ej. <c>NIU</c>, <c>UND</c>, <c>KG</c>).
    /// </summary>
    public string? Unit { get; set; }

    /// <summary>
    /// Descripción del producto o servicio.
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Precio unitario del producto o servicio.
    /// </summary>
    public decimal UnitPrice { get; set; }

    /// <summary>
    /// Importe total de la línea (<c>Quantity * UnitPrice</c> o importe impreso).
    /// </summary>
    public decimal TotalPrice { get; set; }

    /// <summary>
    /// Puntaje de confianza de la extracción de este ítem entre <c>0.0</c> y <c>1.0</c>.
    /// </summary>
    public double Confidence { get; set; } = 0.8;
}
