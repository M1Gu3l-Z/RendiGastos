using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;

namespace RendiGastos.Servicios.Rendiciones;

public sealed class RendicionResumenLista
{
    public required Rendicion Rendicion { get; init; }
    public decimal TotalPen { get; init; }
    public decimal TotalUsd { get; init; }
    public bool TieneGastosPen { get; init; }
    public bool TieneGastosUsd { get; init; }
    public bool EsMultimonedaHistorico => TieneGastosPen && TieneGastosUsd;
}

public sealed class RendicionDetalleInfo
{
    public required Rendicion Rendicion { get; init; }
    public List<Gasto> Gastos { get; init; } = new();
    public decimal TotalPen { get; init; }
    public decimal TotalUsd { get; init; }
    public bool TieneGastosPen { get; init; }
    public bool TieneGastosUsd { get; init; }
    public bool EsMultimonedaHistorico => TieneGastosPen && TieneGastosUsd;
}

public interface IRendicionServicio
{
    Task<IEnumerable<Rendicion>> ObtenerRendicionesAsync();
    Task<IReadOnlyList<RendicionResumenLista>> ObtenerRendicionesConResumenAsync();
    Task<Rendicion?> ObtenerRendicionPorIdAsync(string id);
    Task<RendicionDetalleInfo?> ObtenerDetalleRendicionAsync(string id);
    Task<bool> CrearRendicionAsync(Rendicion rendicion);
    Task<bool> GuardarRendicionAsync(Rendicion rendicion);
    Task<bool> EliminarRendicionAsync(string id);
    string? UltimoError { get; }
}
