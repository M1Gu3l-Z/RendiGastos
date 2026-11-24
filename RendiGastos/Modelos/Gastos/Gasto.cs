using SQLite;

namespace RendiGastos.Modelos.Gastos;

[Table("gastos")]
public class Gasto
{
    [PrimaryKey]
    public string Id { get; set; } = string.Empty;

    [Indexed]
    public string UsuarioId { get; set; } = string.Empty;

    public string Descripcion { get; set; } = string.Empty;
    public decimal Monto { get; set; }
    public string Moneda { get; set; } = "PEN";
    public string SimboloMoneda { get; set; } = "S/";
    public DateTime Fecha { get; set; } = DateTime.Now;

    [Indexed]
    public string CategoriaGastoId { get; set; } = string.Empty;

    [Ignore]
    public CategoriaGasto? Categoria { get; set; }

    [Indexed]
    public string? ComprobanteId { get; set; }

    [Ignore]
    public Comprobante? Comprobante { get; set; }

    public string Estado { get; set; } = "Pendiente"; // Pendiente, En Rendición, Aprobado, Rechazado

    [Indexed]
    public string? RendicionId { get; set; }

    public bool OrigenScanit { get; set; }
}