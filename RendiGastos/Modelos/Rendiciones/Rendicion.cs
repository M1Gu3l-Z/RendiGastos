using SQLite;

namespace RendiGastos.Modelos.Rendiciones;

[Table("rendiciones")]
public class Rendicion
{
    [PrimaryKey]
    public string Id { get; set; } = string.Empty;

    public string Titulo { get; set; } = string.Empty;
    public string Descripcion { get; set; } = string.Empty;
    public DateTime FechaCreacion { get; set; } = DateTime.Now;
    public DateTime? FechaEnvio { get; set; }
    public decimal Total { get; set; }
    public string Moneda { get; set; } = "PEN";
    public string SimboloMoneda { get; set; } = "S/";
    public string Estado { get; set; } = "Borrador"; // Borrador, Enviada, Aprobada, Rechazada

    [Indexed]
    public string UsuarioId { get; set; } = string.Empty;

    public int CantidadGastos { get; set; }

    [Ignore]
    public List<string> GastosIds { get; set; } = new();
}
