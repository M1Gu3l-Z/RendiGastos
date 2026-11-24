using RendiGastos.Modelos.Gastos;

namespace RendiGastos.Servicios.Gastos;

public interface IGastoServicio
{
    Task<IEnumerable<Gasto>> ObtenerGastosAsync();
    Task<Gasto?> ObtenerGastoPorIdAsync(string id);
    Task<bool> GuardarGastoAsync(Gasto gasto);
    Task<bool> EliminarGastoAsync(string id);
    Task<IEnumerable<CategoriaGasto>> ObtenerCategoriasAsync();
    string? UltimoError { get; }
    Gasto? BorradorScanit { get; set; }
}