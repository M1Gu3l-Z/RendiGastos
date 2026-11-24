using SQLite;

namespace RendiGastos.Modelos.Gastos;

[Table("categorias_gasto")]
public class CategoriaGasto
{
    [PrimaryKey]
    public string Id { get; set; } = string.Empty;

    public string Nombre { get; set; } = string.Empty;
    public string? Descripcion { get; set; }
    public bool Activo { get; set; } = true;
}