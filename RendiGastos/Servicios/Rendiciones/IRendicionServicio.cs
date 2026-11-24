using RendiGastos.Modelos.Rendiciones;

namespace RendiGastos.Servicios.Rendiciones;

public interface IRendicionServicio
{
    Task<IEnumerable<Rendicion>> ObtenerRendicionesAsync();
    Task<Rendicion?> ObtenerRendicionPorIdAsync(string id);
    Task<bool> CrearRendicionAsync(Rendicion rendicion);
    Task<bool> GuardarRendicionAsync(Rendicion rendicion);
    Task<bool> EliminarRendicionAsync(string id);
    string? UltimoError { get; }
}
