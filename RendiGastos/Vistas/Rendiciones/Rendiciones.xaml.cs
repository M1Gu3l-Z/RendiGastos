using System.Threading;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Graphics;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Rendiciones;

namespace RendiGastos.Vistas.Rendiciones;

public sealed class RendicionTarjetaItem
{
    public required string Id { get; init; }
    public required string UsuarioId { get; init; }
    public required string Titulo { get; init; }
    public required string Descripcion { get; init; }
    public required string FechaTexto { get; init; }
    public required string MonedaBadge { get; init; }
    public required string CantidadGastosTexto { get; init; }
    public required string TotalPrincipal { get; init; }
    public string TotalSecundario { get; init; } = string.Empty;
    public bool TieneTotalSecundario => !string.IsNullOrWhiteSpace(TotalSecundario);
    public required string EstadoInterno { get; init; }
    public required string EtiquetaEstado { get; init; }
    public required Color EstadoFondo { get; init; }
    public required Color EstadoBorde { get; init; }
    public required Color EstadoTexto { get; init; }
    public decimal TotalPen { get; init; }
    public decimal TotalUsd { get; init; }
    public bool TieneGastosPen { get; init; }
    public bool TieneGastosUsd { get; init; }
}

public partial class Rendiciones : ContentPage
{
    private readonly IRendicionServicio _rendicionServicio;
    private AutenticacionServicio? _authSuscrito;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _solicitudCargaId;
    private bool _navegando;
    private string _filtroEstado = "Todas";
    private List<RendicionTarjetaItem> _todasLasRendiciones = new();

    public Rendiciones(IRendicionServicio rendicionServicio)
    {
        InitializeComponent();
        _rendicionServicio = rendicionServicio ?? throw new ArgumentNullException(nameof(rendicionServicio));

        Loaded += OnRendicionesLoaded;
        Unloaded += OnRendicionesUnloaded;
    }

    private void OnRendicionesLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnRendicionesUnloaded(object? sender, EventArgs e)
    {
        DesuscribirCambiosSesion();
    }

    private IAutenticacionServicio? ObtenerServicioAutenticacion()
    {
        return Handler?.MauiContext?.Services.GetService<IAutenticacionServicio>()
               ?? IPlatformApplication.Current?.Services?.GetService<IAutenticacionServicio>()
               ?? AutenticacionServicio.InstanciaActiva;
    }

    private void SuscribirCambiosSesion()
    {
        var authConcreto = ObtenerServicioAutenticacion() as AutenticacionServicio
                           ?? AutenticacionServicio.InstanciaActiva;
        if (authConcreto is null || ReferenceEquals(_authSuscrito, authConcreto))
            return;

        DesuscribirCambiosSesion();
        _authSuscrito = authConcreto;
        _authSuscrito.SesionCambiada += OnSesionCambiada;
    }

    private void DesuscribirCambiosSesion()
    {
        if (_authSuscrito is not null)
        {
            _authSuscrito.SesionCambiada -= OnSesionCambiada;
            _authSuscrito = null;
        }
    }

    private void OnSesionCambiada()
    {
        Interlocked.Increment(ref _solicitudCargaId);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var (generacion, uid) = ObtenerInstantaneaSesion();
            if (generacion != _generacionSesionActual ||
                !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(uid))
            {
                _generacionSesionActual = generacion;
                _uidSesionActual = uid;
                _filtroEstado = "Todas";
                LimpiarEstadoVisual();
            }
        });
    }

    private (long Generacion, string? Uid) ObtenerInstantaneaSesion()
    {
        var auth = ObtenerServicioAutenticacion();
        if (auth is AutenticacionServicio authConcreto)
            return authConcreto.ObtenerInstantaneaSesion();

        return (0, auth?.ObtenerUidActual());
    }

    private bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (string.IsNullOrWhiteSpace(uidEsperado))
            return false;

        var auth = ObtenerServicioAutenticacion();
        if (auth is AutenticacionServicio authConcreto)
            return authConcreto.EsSesionVigente(generacionEsperada, uidEsperado);

        return string.Equals(auth?.ObtenerUidActual(), uidEsperado, StringComparison.Ordinal);
    }

    private bool EsCargaVigente(long generacionEsperada, string uidEsperado, long cargaId)
    {
        return cargaId == Volatile.Read(ref _solicitudCargaId) &&
               EsSesionVigente(generacionEsperada, uidEsperado);
    }

    private void LimpiarEstadoVisual()
    {
        _todasLasRendiciones = new List<RendicionTarjetaItem>();
        LblTotalRendiciones.Text = "0";
        LblCantidadBorradores.Text = "0";
        LblCantidadPendientesEnvio.Text = "0";

        PanelTotalesMoneda.IsVisible = false;
        CardTotalPen.IsVisible = false;
        CardTotalUsd.IsVisible = false;

        BorderCargando.IsVisible = false;
        BorderError.IsVisible = false;
        BorderSinResultadosFiltro.IsVisible = false;
        ListaRendiciones.ItemsSource = null;
        ListaRendiciones.IsVisible = false;
        BorderVacio.IsVisible = true;
        ActualizarEstilosFiltros();
    }

    private void OnAbrirMenuTapped(object? sender, TappedEventArgs e)
    {
        if (Shell.Current is not null)
        {
            Shell.Current.FlyoutIsPresented = true;
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _navegando = false;
        SuscribirCambiosSesion();

        var cargaId = Interlocked.Increment(ref _solicitudCargaId);
        var (generacion, uid) = ObtenerInstantaneaSesion();

        if (!EsSesionVigente(generacion, uid))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = null;
            _filtroEstado = "Todas";
            LimpiarEstadoVisual();
            return;
        }

        if (generacion != _generacionSesionActual ||
            !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = uid;
            _filtroEstado = "Todas";
            LimpiarEstadoVisual();
        }

        await CargarRendicionesAsync(generacion, uid!, cargaId);
    }

    private async Task CargarRendicionesAsync(long generacion, string uid, long cargaId)
    {
        BorderError.IsVisible = false;
        BorderVacio.IsVisible = false;
        BorderSinResultadosFiltro.IsVisible = false;
        BorderCargando.IsVisible = true;
        ListaRendiciones.IsVisible = false;

        try
        {
            var resumenes = (await _rendicionServicio.ObtenerRendicionesConResumenAsync())
                .Where(r => string.Equals(r.Rendicion.UsuarioId, uid, StringComparison.Ordinal))
                .ToList();

            if (!EsCargaVigente(generacion, uid, cargaId))
                return;

            if (!string.IsNullOrWhiteSpace(_rendicionServicio.UltimoError) && resumenes.Count == 0)
            {
                BorderCargando.IsVisible = false;
                LblMensajeError.Text = _rendicionServicio.UltimoError;
                BorderError.IsVisible = true;
                return;
            }

            _todasLasRendiciones = resumenes.Select(ConstruirTarjeta).ToList();

            BorderCargando.IsVisible = false;
            AplicarFiltroYResumen();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar rendiciones: {ex.Message}");
            if (EsCargaVigente(generacion, uid, cargaId))
            {
                BorderCargando.IsVisible = false;
                LblMensajeError.Text = "Ocurrió un problema al consultar las rendiciones.";
                BorderError.IsVisible = true;
            }
        }
    }

    private static string NormalizarMoneda(string? moneda)
    {
        var limpio = moneda?.Trim().ToUpperInvariant() ?? string.Empty;
        if (limpio == "USD" || limpio == "$" || limpio == "US$" || limpio == "DOLARES" || limpio == "DÓLARES")
            return "USD";

        return "PEN";
    }

    private static RendicionTarjetaItem ConstruirTarjeta(RendicionResumenLista resumen)
    {
        var r = resumen.Rendicion;
        string estado = string.IsNullOrWhiteSpace(r.Estado) ? "Borrador" : r.Estado.Trim();

        string etiquetaEstado;
        Color fondo;
        Color borde;
        Color texto;

        if (string.Equals(estado, "Aprobada", StringComparison.OrdinalIgnoreCase))
        {
            etiquetaEstado = "Aprobada";
            fondo = Color.FromArgb("#E8F8F0");
            borde = Color.FromArgb("#2DBD73");
            texto = Color.FromArgb("#1E8E53");
        }
        else if (string.Equals(estado, "Rechazada", StringComparison.OrdinalIgnoreCase))
        {
            etiquetaEstado = "Rechazada";
            fondo = Color.FromArgb("#FEE2E2");
            borde = Color.FromArgb("#EF4444");
            texto = Color.FromArgb("#991B1B");
        }
        else if (string.Equals(estado, "Enviada", StringComparison.OrdinalIgnoreCase))
        {
            etiquetaEstado = "Pendiente de envío";
            fondo = Color.FromArgb("#EAF5FB");
            borde = Color.FromArgb("#1686A3");
            texto = Color.FromArgb("#124B63");
        }
        else
        {
            etiquetaEstado = "Borrador";
            fondo = Color.FromArgb("#FEF3C7");
            borde = Color.FromArgb("#F59E0B");
            texto = Color.FromArgb("#B45309");
        }

        string totalPrincipal;
        string totalSecundario = string.Empty;
        string monedaBadge;

        if (resumen.EsMultimonedaHistorico)
        {
            totalPrincipal = $"S/ {resumen.TotalPen:N2}";
            totalSecundario = $"$ {resumen.TotalUsd:N2}";
            monedaBadge = "PEN · USD";
        }
        else
        {
            string moneda = resumen.TieneGastosUsd
                ? "USD"
                : (resumen.TieneGastosPen ? "PEN" : NormalizarMoneda(r.Moneda));
            decimal total = moneda == "USD"
                ? (resumen.TieneGastosUsd ? resumen.TotalUsd : r.Total)
                : (resumen.TieneGastosPen ? resumen.TotalPen : r.Total);

            totalPrincipal = moneda == "USD" ? $"$ {total:N2}" : $"S/ {total:N2}";
            monedaBadge = moneda;
        }

        return new RendicionTarjetaItem
        {
            Id = r.Id,
            UsuarioId = r.UsuarioId,
            Titulo = r.Titulo,
            Descripcion = string.IsNullOrWhiteSpace(r.Descripcion) ? "Sin descripción" : r.Descripcion,
            FechaTexto = r.FechaCreacion.ToString("dd/MM/yyyy"),
            MonedaBadge = monedaBadge,
            CantidadGastosTexto = $"{r.CantidadGastos} comprobante{(r.CantidadGastos == 1 ? string.Empty : "s")}",
            TotalPrincipal = totalPrincipal,
            TotalSecundario = totalSecundario,
            EstadoInterno = estado,
            EtiquetaEstado = etiquetaEstado,
            EstadoFondo = fondo,
            EstadoBorde = borde,
            EstadoTexto = texto,
            TotalPen = resumen.TotalPen,
            TotalUsd = resumen.TotalUsd,
            TieneGastosPen = resumen.TieneGastosPen,
            TieneGastosUsd = resumen.TieneGastosUsd
        };
    }

    private void AplicarFiltroYResumen()
    {
        ActualizarEstilosFiltros();

        // Conteos globales del usuario
        LblTotalRendiciones.Text = _todasLasRendiciones.Count.ToString();
        LblCantidadBorradores.Text = _todasLasRendiciones.Count(r => string.Equals(r.EstadoInterno, "Borrador", StringComparison.OrdinalIgnoreCase)).ToString();
        LblCantidadPendientesEnvio.Text = _todasLasRendiciones.Count(r => string.Equals(r.EstadoInterno, "Enviada", StringComparison.OrdinalIgnoreCase)).ToString();

        var filtradas = _filtroEstado switch
        {
            "Borrador" => _todasLasRendiciones.Where(r => string.Equals(r.EstadoInterno, "Borrador", StringComparison.OrdinalIgnoreCase)).ToList(),
            "Enviada" => _todasLasRendiciones.Where(r => string.Equals(r.EstadoInterno, "Enviada", StringComparison.OrdinalIgnoreCase)).ToList(),
            "Aprobada" => _todasLasRendiciones.Where(r => string.Equals(r.EstadoInterno, "Aprobada", StringComparison.OrdinalIgnoreCase)).ToList(),
            "Rechazada" => _todasLasRendiciones.Where(r => string.Equals(r.EstadoInterno, "Rechazada", StringComparison.OrdinalIgnoreCase)).ToList(),
            _ => _todasLasRendiciones.ToList()
        };

        // Visualización dinámica de monedas: mostrar únicamente monedas con gastos registrados
        // dentro del conjunto consultado; nunca mostrar una segunda moneda en 0.00.
        bool hayPen = filtradas.Any(r => r.TieneGastosPen);
        bool hayUsd = filtradas.Any(r => r.TieneGastosUsd);
        decimal sumaPen = filtradas.Sum(r => r.TotalPen);
        decimal sumaUsd = filtradas.Sum(r => r.TotalUsd);

        CardTotalPen.IsVisible = hayPen;
        CardTotalUsd.IsVisible = hayUsd;
        if (hayPen) LblTotalPen.Text = $"S/ {sumaPen:N2}";
        if (hayUsd) LblTotalUsd.Text = $"$ {sumaUsd:N2}";
        PanelTotalesMoneda.IsVisible = hayPen || hayUsd;

        BorderError.IsVisible = false;
        BorderCargando.IsVisible = false;

        if (_todasLasRendiciones.Count == 0)
        {
            ListaRendiciones.ItemsSource = null;
            ListaRendiciones.IsVisible = false;
            BorderSinResultadosFiltro.IsVisible = false;
            BorderVacio.IsVisible = true;
            return;
        }

        if (filtradas.Count == 0)
        {
            ListaRendiciones.ItemsSource = null;
            ListaRendiciones.IsVisible = false;
            BorderVacio.IsVisible = false;
            BorderSinResultadosFiltro.IsVisible = true;
            return;
        }

        BorderVacio.IsVisible = false;
        BorderSinResultadosFiltro.IsVisible = false;
        ListaRendiciones.ItemsSource = filtradas;
        ListaRendiciones.IsVisible = true;
    }

    private void ActualizarEstilosFiltros()
    {
        AplicarEstiloChip(BtnFiltroTodas, _filtroEstado == "Todas");
        AplicarEstiloChip(BtnFiltroBorradores, _filtroEstado == "Borrador");
        AplicarEstiloChip(BtnFiltroPendientesEnvio, _filtroEstado == "Enviada");
        AplicarEstiloChip(BtnFiltroAprobadas, _filtroEstado == "Aprobada");
        AplicarEstiloChip(BtnFiltroRechazadas, _filtroEstado == "Rechazada");
    }

    private static void AplicarEstiloChip(Button boton, bool activo)
    {
        boton.BackgroundColor = Color.FromArgb(activo ? "#124B63" : "#FFFFFF");
        boton.TextColor = Color.FromArgb(activo ? "#FFFFFF" : "#124B63");
        boton.BorderColor = Color.FromArgb(activo ? "#124B63" : "#D7E7EE");
    }

    private void SeleccionarFiltro(string estado)
    {
        _filtroEstado = estado;
        AplicarFiltroYResumen();
    }

    private void OnFiltroTodasClicked(object? sender, EventArgs e) => SeleccionarFiltro("Todas");
    private void OnFiltroBorradoresClicked(object? sender, EventArgs e) => SeleccionarFiltro("Borrador");
    private void OnFiltroPendientesEnvioClicked(object? sender, EventArgs e) => SeleccionarFiltro("Enviada");
    private void OnFiltroAprobadasClicked(object? sender, EventArgs e) => SeleccionarFiltro("Aprobada");
    private void OnFiltroRechazadasClicked(object? sender, EventArgs e) => SeleccionarFiltro("Rechazada");

    private async void OnReintentarClicked(object? sender, EventArgs e)
    {
        var cargaId = Interlocked.Increment(ref _solicitudCargaId);
        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarEstadoVisual();
            return;
        }

        await CargarRendicionesAsync(generacion, uid!, cargaId);
    }

    private async void OnRendicionTapped(object? sender, TappedEventArgs e)
    {
        if (_navegando)
            return;

        if (sender is not Border border || border.BindingContext is not RendicionTarjetaItem item)
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid) ||
            !string.Equals(item.UsuarioId, uid, StringComparison.Ordinal))
        {
            return;
        }

        _navegando = true;
        try
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync($"{Rutas.DetalleRendicion}?id={Uri.EscapeDataString(item.Id)}", animate: false);
            }
        }
        finally
        {
            _navegando = false;
        }
    }

    private async void OnNuevaRendicionClicked(object? sender, EventArgs e)
    {
        if (_navegando)
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
            return;

        _navegando = true;
        try
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync(Rutas.CrearRendicion, animate: false);
            }
        }
        finally
        {
            _navegando = false;
        }
    }
}
