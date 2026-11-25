using System.Threading;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Rendiciones;

namespace RendiGastos.Vistas.Rendiciones;

public partial class Rendiciones : ContentPage
{
    private readonly IRendicionServicio _rendicionServicio;
    private AutenticacionServicio? _authSuscrito;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _solicitudCargaId;
    private bool _operacionAccionEnCurso;
    private bool _navegando = false;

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
        LblTotalRendido.Text = "S/ 0.00";
        LblCantidadRendiciones.Text = "0 informes";
        ListaRendiciones.ItemsSource = null;
        ListaRendiciones.IsVisible = false;
        BorderVacio.IsVisible = true;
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
            LimpiarEstadoVisual();
            return;
        }

        if (generacion != _generacionSesionActual ||
            !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = uid;
            LimpiarEstadoVisual();
        }

        await CargarRendicionesAsync(generacion, uid!, cargaId);
    }

    private async Task CargarRendicionesAsync(long generacion, string uid, long cargaId)
    {
        try
        {
            var items = (await _rendicionServicio.ObtenerRendicionesAsync())
                .Where(r => string.Equals(r.UsuarioId, uid, StringComparison.Ordinal))
                .ToList();

            if (!EsCargaVigente(generacion, uid, cargaId))
                return;

            decimal suma = items.Sum(r => r.Total);

            LblTotalRendido.Text = $"S/ {suma:N2}";
            LblCantidadRendiciones.Text = $"{items.Count} informe{(items.Count != 1 ? "s" : "")}";

            if (items.Count == 0)
            {
                ListaRendiciones.ItemsSource = null;
                ListaRendiciones.IsVisible = false;
                BorderVacio.IsVisible = true;
            }
            else
            {
                ListaRendiciones.ItemsSource = items;
                ListaRendiciones.IsVisible = true;
                BorderVacio.IsVisible = false;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar rendiciones: {ex.Message}");
            if (EsCargaVigente(generacion, uid, cargaId))
            {
                LimpiarEstadoVisual();
            }
        }
    }

    private async void OnRendicionTapped(object? sender, TappedEventArgs e)
    {
        if (_operacionAccionEnCurso)
            return;

        if (sender is not Border border || border.BindingContext is not Rendicion rendicion)
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
            return;

        _operacionAccionEnCurso = true;
        try
        {
            string accion = await DisplayActionSheet(
                $"{rendicion.Titulo} (S/ {rendicion.Total:N2})",
                "Cancelar",
                "Eliminar rendición",
                "Enviar a Aprobación",
                "Marcar como Aprobada",
                "Volver a Borrador");

            if (!EsSesionVigente(generacion, uid))
                return;

            if (accion == "Enviar a Aprobación")
            {
                rendicion.Estado = "Enviada";
                rendicion.FechaEnvio = DateTime.Now;
                await _rendicionServicio.GuardarRendicionAsync(rendicion);
                if (EsSesionVigente(generacion, uid))
                    await CargarRendicionesAsync(generacion, uid!, Interlocked.Increment(ref _solicitudCargaId));
            }
            else if (accion == "Marcar como Aprobada")
            {
                rendicion.Estado = "Aprobada";
                await _rendicionServicio.GuardarRendicionAsync(rendicion);
                if (EsSesionVigente(generacion, uid))
                    await CargarRendicionesAsync(generacion, uid!, Interlocked.Increment(ref _solicitudCargaId));
            }
            else if (accion == "Volver a Borrador")
            {
                rendicion.Estado = "Borrador";
                await _rendicionServicio.GuardarRendicionAsync(rendicion);
                if (EsSesionVigente(generacion, uid))
                    await CargarRendicionesAsync(generacion, uid!, Interlocked.Increment(ref _solicitudCargaId));
            }
            else if (accion == "Eliminar rendición" && !string.IsNullOrWhiteSpace(rendicion.Id))
            {
                bool confirmar = await DisplayAlert(
                    "Eliminar rendición",
                    $"¿Estás seguro de eliminar \"{rendicion.Titulo}\"?",
                    "Sí, eliminar",
                    "Cancelar");

                if (!EsSesionVigente(generacion, uid))
                    return;

                if (confirmar)
                {
                    await _rendicionServicio.EliminarRendicionAsync(rendicion.Id);
                    if (EsSesionVigente(generacion, uid))
                        await CargarRendicionesAsync(generacion, uid!, Interlocked.Increment(ref _solicitudCargaId));
                }
            }
        }
        finally
        {
            _operacionAccionEnCurso = false;
        }
    }

    private async void OnNuevaRendicionClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;

        await Shell.Current.GoToAsync(Rutas.CrearRendicion, animate: false);
    }
}
