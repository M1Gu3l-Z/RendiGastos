using SQLite;

namespace RendiGastos.Modelos.Rendiciones;

[Table("rendiciones_gastos")]
public class RendicionGasto
{
    [PrimaryKey]
    public string Id { get; set; } = string.Empty;

    [Indexed]
    public string RendicionId { get; set; } = string.Empty;

    [Indexed]
    public string GastoId { get; set; } = string.Empty;

    public decimal Monto { get; set; }
}
