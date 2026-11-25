using System.Threading;
using Microsoft.Maui.ApplicationModel;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;
using RendiGastos.Servicios.Rendiciones;

namespace RendiGastos.Vistas.Gastos;

[QueryProperty(nameof(GastoId), "id")]
public partial class DetalleGasto : ContentPage
{
    private readonly IGastoServicio _gastoServicio;
    private AutenticacionServicio? _authSuscrito;
    private Gasto? _gastoActual;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _gastoActualGeneracion;
    private string? _gastoActualUid;
    private long _solicitudCargaId;

    public string? GastoId { get; set; }

    public DetalleGasto(IGastoServicio gastoServicio)
    {
        InitializeComponent();
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));

        Loaded += OnDetalleGastoLoaded;
        Unloaded += OnDetalleGastoUnloaded;
    }

    private void OnDetalleGastoLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnDetalleGastoUnloaded(object? sender, EventArgs e)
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

    private (long Generacion, string? Uid) ObtenerInstantaneaSesion()
    {
        var auth = ObtenerServicioAutenticacion();
        if (auth is AutenticacionServicio authConcreto)
            return authConcreto.ObtenerInstantaneaSesion();

        return (0, auth?.ObtenerUidActual());
    }

    private bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (string.IsNullOrWhiteSpace(uidEsperado) ||
            string.Equals(uidEsperado, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var auth = ObtenerServicioAutenticacion();
        if (auth is AutenticacionServicio authConcreto)
            return authConcreto.EsSesionVigente(generacionEsperada, uidEsperado);

        return string.Equals(auth?.ObtenerUidActual(), uidEsperado, StringComparison.Ordinal);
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
                LimpiarDetalleActual(mostrarNoEncontrado: false);
            }
        });
    }

    private void LimpiarDetalleActual(bool mostrarNoEncontrado)
    {
        _gastoActual = null;
        _gastoActualGeneracion = 0;
        _gastoActualUid = null;
        BtnEliminar.IsVisible = false;
        CardPrincipal.IsVisible = false;
        CardDetalles.IsVisible = false;
        BorderNoEncontrado.IsVisible = mostrarNoEncontrado;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        SuscribirCambiosSesion();

        var solicitudId = Interlocked.Increment(ref _solicitudCargaId);
        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = null;
            LimpiarDetalleActual(mostrarNoEncontrado: false);
            return;
        }

        _generacionSesionActual = generacion;
        _uidSesionActual = uid;

        var id = GastoId;
        if (string.IsNullOrWhiteSpace(id))
        {
            var url = Shell.Current?.CurrentState?.Location?.ToString() ?? string.Empty;
            id = ExtraerIdDeUrl(url);
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            LimpiarDetalleActual(mostrarNoEncontrado: true);
            return;
        }

        await CargarDetalleAsync(id, generacion, uid!, solicitudId);
    }

    private static string? ExtraerIdDeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var match = System.Text.RegularExpressions.Regex.Match(url, @"[?&]id=([^&?]+)");
        return match.Success ? match.Groups[1].Value : null;
    }

    private async Task CargarDetalleAsync(string id, long generacion, string uid, long solicitudId)
    {
        try
        {
            var gasto = await _gastoServicio.ObtenerGastoPorIdAsync(id);

            if (solicitudId != Volatile.Read(ref _solicitudCargaId) ||
                !EsSesionVigente(generacion, uid))
            {
                return;
            }

            if (gasto is null || !string.Equals(gasto.UsuarioId, uid, StringComparison.Ordinal))
            {
                LimpiarDetalleActual(mostrarNoEncontrado: true);
                return;
            }

            _gastoActual = gasto;
            _gastoActualGeneracion = generacion;
            _gastoActualUid = uid;

            string simbolo = string.Equals(gasto.Moneda, "USD", StringComparison.OrdinalIgnoreCase)
                ? "$"
                : (!string.IsNullOrWhiteSpace(gasto.SimboloMoneda) ? gasto.SimboloMoneda : "S/");
            LblSimboloMoneda.Text = simbolo;
            LblMonto.Text = gasto.Monto.ToString("N2");
            LblEstado.Text = gasto.Estado;
            ActualizarColorEstado(gasto.Estado);

            LblOrigen.Text = gasto.OrigenScanit ? "Scanit 2.0 ⚡" : "Registro Manual";
            LblDescripcion.Text = gasto.Descripcion;
            LblFecha.Text = gasto.Fecha.ToString("dd/MM/yyyy");
            LblCategoria.Text = gasto.Categoria?.Nombre ?? "Servicios y Otros";
            LblComprobante.Text = !string.IsNullOrWhiteSpace(gasto.Comprobante?.TipoComprobante)
                ? gasto.Comprobante.TipoComprobante
                : "Factura / Boleta";
            LblRuc.Text = !string.IsNullOrWhiteSpace(gasto.Comprobante?.RucEmisor)
                ? gasto.Comprobante.RucEmisor
                : "No especificado";
            LblSerieNumero.Text = !string.IsNullOrWhiteSpace(gasto.Comprobante?.SerieNumero)
                ? gasto.Comprobante.SerieNumero
                : "No especificado";

            decimal subtotal = gasto.Comprobante is { Subtotal: > 0 }
                ? gasto.Comprobante.Subtotal
                : Math.Round(gasto.Monto / 1.18m, 2);
            decimal igv = gasto.Comprobante is { Igv: > 0 }
                ? gasto.Comprobante.Igv
                : Math.Round(gasto.Monto - subtotal, 2);

            LblSubtotal.Text = $"{simbolo} {subtotal:N2}";
            LblIgv.Text = $"{simbolo} {igv:N2}";

            bool puedeEliminar = !string.Equals(gasto.Estado, "Aprobado", StringComparison.OrdinalIgnoreCase) &&
                                 !string.Equals(gasto.Estado, "Rechazado", StringComparison.OrdinalIgnoreCase);

            if (puedeEliminar && !string.IsNullOrWhiteSpace(gasto.RendicionId))
            {
                var rendicionServicio = Handler?.MauiContext?.Services.GetService<IRendicionServicio>()
                                        ?? IPlatformApplication.Current?.Services?.GetService<IRendicionServicio>();
                if (rendicionServicio is not null)
                {
                    var rendicionAsociada = await rendicionServicio.ObtenerRendicionPorIdAsync(gasto.RendicionId);
                    if (solicitudId != Volatile.Read(ref _solicitudCargaId) ||
                        !EsSesionVigente(generacion, uid))
                    {
                        return;
                    }

                    puedeEliminar = rendicionAsociada is not null &&
                                    string.Equals(rendicionAsociada.Estado, "Borrador", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    puedeEliminar = false;
                }
            }

            BtnEliminar.IsVisible = puedeEliminar;
            CardPrincipal.IsVisible = true;
            CardDetalles.IsVisible = true;
            BorderNoEncontrado.IsVisible = false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar detalle: {ex.Message}");
            if (solicitudId == Volatile.Read(ref _solicitudCargaId) && EsSesionVigente(generacion, uid))
            {
                LimpiarDetalleActual(mostrarNoEncontrado: true);
            }
        }
    }

    private void ActualizarColorEstado(string estado)
    {
        if (string.Equals(estado, "Aprobado", StringComparison.OrdinalIgnoreCase))
        {
            BorderEstado.BackgroundColor = Color.FromArgb("#E8F8F0");
            BorderEstado.Stroke = Color.FromArgb("#2DBD73");
            LblEstado.TextColor = Color.FromArgb("#1E8E53");
        }
        else if (string.Equals(estado, "Rechazado", StringComparison.OrdinalIgnoreCase))
        {
            BorderEstado.BackgroundColor = Color.FromArgb("#FEE2E2");
            BorderEstado.Stroke = Color.FromArgb("#EF4444");
            LblEstado.TextColor = Color.FromArgb("#991B1B");
        }
        else if (string.Equals(estado, "En Rendición", StringComparison.OrdinalIgnoreCase))
        {
            BorderEstado.BackgroundColor = Color.FromArgb("#EAF5FB");
            BorderEstado.Stroke = Color.FromArgb("#1686A3");
            LblEstado.TextColor = Color.FromArgb("#124B63");
        }
        else
        {
            BorderEstado.BackgroundColor = Color.FromArgb("#FEF3C7");
            BorderEstado.Stroke = Color.FromArgb("#F59E0B");
            LblEstado.TextColor = Color.FromArgb("#B45309");
        }
    }

    private async void OnEliminarClicked(object? sender, EventArgs e)
    {
        var gasto = _gastoActual;
        var generacion = _gastoActualGeneracion;
        var uid = _gastoActualUid;
        if (gasto is null || string.IsNullOrWhiteSpace(gasto.Id) || !EsSesionVigente(generacion, uid))
            return;

        bool confirmar = await DisplayAlertAsync(
            "Eliminar gasto",
            $"¿Deseas eliminar el gasto \"{gasto.Descripcion}\"?",
            "Sí, eliminar",
            "Cancelar");

        if (!confirmar)
            return;

        if (!EsSesionVigente(generacion, uid) || !ReferenceEquals(_gastoActual, gasto))
            return;

        bool eliminado = _gastoServicio is GastoServicio gastoServicioConcreto
            ? await gastoServicioConcreto.EliminarGastoSiSesionVigenteAsync(gasto.Id, generacion, uid)
            : await _gastoServicio.EliminarGastoAsync(gasto.Id);

        if (!EsSesionVigente(generacion, uid))
            return;

        if (eliminado)
        {
            LimpiarDetalleActual(mostrarNoEncontrado: false);
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync("..", animate: false);
            }
        }
        else
        {
            string mensajeError = _gastoServicio.UltimoError ?? "No se pudo eliminar el gasto.";
            await DisplayAlertAsync("Error", mensajeError, "Aceptar");
        }
    }

    private async void OnVolverClicked(object? sender, EventArgs e)
    {
        if (Shell.Current is not null)
        {
            await Shell.Current.GoToAsync("..", animate: false);
        }
    }
}
