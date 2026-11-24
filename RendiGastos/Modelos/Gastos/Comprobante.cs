using SQLite;

namespace RendiGastos.Modelos.Gastos;

[Table("comprobantes")]
public class Comprobante
{
    [PrimaryKey]
    public string Id { get; set; } = string.Empty;

    public string TipoComprobante { get; set; } = string.Empty; // Factura, Boleta, Nota de Crédito, Ticket, etc.
    public string SerieNumero { get; set; } = string.Empty;
    public string RucEmisor { get; set; } = string.Empty;
    public string RazonSocialEmisor { get; set; } = string.Empty;
    public DateTime FechaEmision { get; set; } = DateTime.Today;
    public string Moneda { get; set; } = "PEN";
    public string SimboloMoneda { get; set; } = "S/";
    public decimal Subtotal { get; set; }
    public decimal Igv { get; set; }
    public decimal Total { get; set; }
    public double ConfianzaOcr { get; set; }
    public string? ImagenRuta { get; set; }
    public string? ItemsResumen { get; set; }
}