using System.Globalization;
using Microsoft.Maui.ApplicationModel;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;

namespace RendiGastos.Vistas.Gastos;

public partial class CrearGasto : ContentPage
{
    private readonly IGastoServicio _gastoServicio;
    private readonly IAutenticacionServicio _autenticacion;
    private AutenticacionServicio? _authSuscrito;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _borradorGeneracionSesion;
    private string? _borradorUidSesion;
    private bool _navegando = false;
    private List<CategoriaGasto> _categorias = new();
    private Gasto? _borradorCargado;
    private string _monedaPredeterminada = "PEN";

    private static readonly List<string> TiposComprobante = new()
    {
        "Factura Electrónica",
        "Boleta de Venta",
        "Recibo por Honorarios",
        "Nota de Crédito",
        "Ticket / Recibo"
    };

    private static string SimboloDeMoneda(string moneda) =>
        string.Equals(moneda, "USD", StringComparison.OrdinalIgnoreCase) ? "$" : "S/";

    public CrearGasto(IGastoServicio gastoServicio, IAutenticacionServicio autenticacion)
    {
        InitializeComponent();
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));
        _autenticacion = autenticacion ?? throw new ArgumentNullException(nameof(autenticacion));

        Loaded += OnCrearGastoLoaded;
        Unloaded += OnCrearGastoUnloaded;
    }

    private void OnCrearGastoLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnCrearGastoUnloaded(object? sender, EventArgs e)
    {
        DesuscribirCambiosSesion();
    }

    private void SuscribirCambiosSesion()
    {
        var authConcreto = _autenticacion as AutenticacionServicio ?? AutenticacionServicio.InstanciaActiva;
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
        if (_autenticacion is AutenticacionServicio authConcreto)
            return authConcreto.ObtenerInstantaneaSesion();

        return (0, _autenticacion.ObtenerUidActual());
    }

    private bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (string.IsNullOrWhiteSpace(uidEsperado) ||
            string.Equals(uidEsperado, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_autenticacion is AutenticacionServicio authConcreto)
            return authConcreto.EsSesionVigente(generacionEsperada, uidEsperado);

        return string.Equals(_autenticacion.ObtenerUidActual(), uidEsperado, StringComparison.Ordinal);
    }

    private void OnSesionCambiada()
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var (generacion, uid) = ObtenerInstantaneaSesion();
            if (generacion != _generacionSesionActual ||
                !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(uid))
            {
                _generacionSesionActual = generacion;
                _uidSesionActual = uid;
                LimpiarFormularioYBorrador();
            }
        });
    }

    private void LimpiarFormularioYBorrador()
    {
        _borradorCargado = null;
        _borradorGeneracionSesion = 0;
        _borradorUidSesion = null;
        _monedaPredeterminada = "PEN";
        _navegando = false;
        BannerScanit.IsVisible = false;
        ErrorBorder.IsVisible = false;
        LblError.Text = string.Empty;
        TxtDescripcion.Text = string.Empty;
        TxtMonto.Text = string.Empty;
        TxtRuc.Text = string.Empty;
        TxtSerieNumero.Text = string.Empty;
        DpFecha.Date = DateTime.Today;
        LblMontoMoneda.Text = "Importe Total (S/) *";
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        SuscribirCambiosSesion();
        _navegando = false;
        ErrorBorder.IsVisible = false;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = null;
            LimpiarFormularioYBorrador();
            return;
        }

        _generacionSesionActual = generacion;
        _uidSesionActual = uid;

        PkTipoComprobante.ItemsSource = TiposComprobante;
        PkTipoComprobante.SelectedIndex = 0;

        await CargarCategoriasAsync(generacion, uid!);
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarFormularioYBorrador();
            return;
        }

        // Consumir borrador Scanit de forma atómica y vinculada a la sesión vigente.
        Gasto? borrador = null;
        if (_gastoServicio is GastoServicio gastoServicioConcreto)
        {
            gastoServicioConcreto.TryConsumirBorradorScanit(generacion, uid, out borrador);
        }
        else
        {
            borrador = _gastoServicio.BorradorScanit;
            if (borrador is not null)
            {
                _gastoServicio.BorradorScanit = null;
            }
        }

        if (borrador is not null)
        {
            _borradorCargado = borrador;
            _borradorGeneracionSesion = generacion;
            _borradorUidSesion = uid;

            var monedaBorrador = !string.IsNullOrWhiteSpace(_borradorCargado.Moneda)
                ? _borradorCargado.Moneda
                : (_borradorCargado.Comprobante?.Moneda ?? "PEN");
            var simboloBorrador = SimboloDeMoneda(monedaBorrador);
            LblMontoMoneda.Text = $"Importe Total ({simboloBorrador}) *";

            BannerScanit.IsVisible = true;
            TxtDescripcion.Text = _borradorCargado.Descripcion;
            TxtMonto.Text = _borradorCargado.Monto > 0
                ? _borradorCargado.Monto.ToString("0.00", CultureInfo.InvariantCulture)
                : string.Empty;
            DpFecha.Date = _borradorCargado.Fecha;
            TxtRuc.Text = _borradorCargado.Comprobante?.RucEmisor ?? string.Empty;
            TxtSerieNumero.Text = _borradorCargado.Comprobante?.SerieNumero ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(_borradorCargado.Comprobante?.TipoComprobante))
            {
                int idxTipo = TiposComprobante.FindIndex(t =>
                    string.Equals(t, _borradorCargado.Comprobante.TipoComprobante, StringComparison.OrdinalIgnoreCase));
                if (idxTipo >= 0)
                {
                    PkTipoComprobante.SelectedIndex = idxTipo;
                }
            }

            if (!string.IsNullOrWhiteSpace(_borradorCargado.CategoriaGastoId) && _categorias.Count > 0)
            {
                int idxCat = _categorias.FindIndex(c =>
                    string.Equals(c.Id, _borradorCargado.CategoriaGastoId, StringComparison.OrdinalIgnoreCase));
                if (idxCat >= 0)
                {
                    PkCategoria.SelectedIndex = idxCat;
                }
            }
        }
        else
        {
            LimpiarFormularioYBorrador();

            // Aplicar preferencias del usuario como valores iniciales (solo gasto nuevo, sin borrador Scanit)
            AplicarPreferenciasUsuario(uid!);
        }
    }

    private void AplicarPreferenciasUsuario(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid) ||
            string.Equals(uid, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Moneda predeterminada
        var monedaGuardada = Preferences.Get($"pref_moneda_{uid}", "PEN");
        if (monedaGuardada == "PEN" || monedaGuardada == "USD")
        {
            _monedaPredeterminada = monedaGuardada;
        }
        else
        {
            _monedaPredeterminada = "PEN";
        }

        var simbolo = SimboloDeMoneda(_monedaPredeterminada);
        LblMontoMoneda.Text = $"Importe Total ({simbolo}) *";

        // Categoría predeterminada (solo si existe en la lista cargada)
        var categoriaGuardada = Preferences.Get($"pref_categoria_{uid}", string.Empty);
        if (!string.IsNullOrWhiteSpace(categoriaGuardada) && _categorias.Count > 0)
        {
            int idxCat = _categorias.FindIndex(c =>
                string.Equals(c.Id, categoriaGuardada, StringComparison.OrdinalIgnoreCase));
            if (idxCat >= 0)
            {
                PkCategoria.SelectedIndex = idxCat;
            }
        }
    }

    private async Task CargarCategoriasAsync(long generacion, string uid)
    {
        try
        {
            var categorias = (await _gastoServicio.ObtenerCategoriasAsync()).ToList();
            if (!EsSesionVigente(generacion, uid))
                return;

            _categorias = categorias;

            if (_categorias.Count > 0)
            {
                PkCategoria.ItemsSource = _categorias.Select(c => c.Nombre).ToList();
                if (PkCategoria.SelectedIndex < 0)
                {
                    PkCategoria.SelectedIndex = 0;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar categorías: {ex.Message}");
        }
    }

    private async void OnGuardarClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarFormularioYBorrador();
            MostrarError("Tu sesión expiró, inicia sesión de nuevo.");
            return;
        }

        if (_borradorCargado is not null &&
            (_borradorGeneracionSesion != generacion ||
             !string.Equals(_borradorUidSesion, uid, StringComparison.Ordinal)))
        {
            LimpiarFormularioYBorrador();
            MostrarError("Tu sesión cambió; vuelve a ingresar los datos del gasto.");
            return;
        }

        string descripcion = TxtDescripcion.Text?.Trim() ?? string.Empty;
        string montoTexto = (TxtMonto.Text?.Trim() ?? string.Empty).Replace(',', '.');

        if (string.IsNullOrWhiteSpace(descripcion))
        {
            MostrarError("Por favor ingresa una descripción o proveedor para el gasto.");
            return;
        }

        if (!decimal.TryParse(montoTexto, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal monto) || monto <= 0)
        {
            MostrarError("Por favor ingresa un monto válido mayor a cero.");
            return;
        }

        var categoriaSeleccionada = (_categorias.Count > 0 && PkCategoria.SelectedIndex >= 0 && PkCategoria.SelectedIndex < _categorias.Count)
            ? _categorias[PkCategoria.SelectedIndex]
            : new CategoriaGasto { Id = "cat_servicios", Nombre = "Servicios y Otros" };

        _navegando = true;
        try
        {
            decimal subtotal = Math.Round(monto / 1.18m, 2);
            decimal igv = Math.Round(monto - subtotal, 2);

            var comprobante = _borradorCargado?.Comprobante ?? new Comprobante
            {
                Id = Guid.NewGuid().ToString("N")
            };

            comprobante.TipoComprobante = PkTipoComprobante.SelectedItem?.ToString() ?? "Factura Electrónica";
            comprobante.RucEmisor = TxtRuc.Text?.Trim() ?? string.Empty;
            comprobante.SerieNumero = TxtSerieNumero.Text?.Trim() ?? string.Empty;
            comprobante.RazonSocialEmisor = descripcion;
            comprobante.FechaEmision = DpFecha.Date ?? DateTime.Today;
            comprobante.Subtotal = subtotal;
            comprobante.Igv = igv;
            comprobante.Total = monto;

            // Aplicar moneda predeterminada del usuario solo en gastos nuevos (sin borrador Scanit).
            // No se modifican gastos existentes ni se convierten importes.
            if (_borradorCargado is null)
            {
                comprobante.Moneda = _monedaPredeterminada;
                comprobante.SimboloMoneda = SimboloDeMoneda(_monedaPredeterminada);
            }

            var nuevoGasto = new Gasto
            {
                Descripcion = descripcion,
                Monto = monto,
                Moneda = comprobante.Moneda,
                SimboloMoneda = comprobante.SimboloMoneda,
                Fecha = DpFecha.Date ?? DateTime.Now,
                Estado = "Pendiente",
                CategoriaGastoId = categoriaSeleccionada.Id,
                Categoria = categoriaSeleccionada,
                ComprobanteId = comprobante.Id,
                Comprobante = comprobante,
                OrigenScanit = _borradorCargado?.OrigenScanit ?? false
            };

            bool guardado = _gastoServicio is GastoServicio gastoServicioConcreto
                ? await gastoServicioConcreto.GuardarGastoSiSesionVigenteAsync(nuevoGasto, generacion, uid)
                : await _gastoServicio.GuardarGastoAsync(nuevoGasto);

            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarFormularioYBorrador();
                return;
            }

            if (guardado)
            {
                _borradorCargado = null;
                _borradorGeneracionSesion = 0;
                _borradorUidSesion = null;
                await DisplayAlertAsync("Éxito", "Gasto registrado correctamente en RendiGastos.", "Aceptar");
                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarFormularioYBorrador();
                    return;
                }
                await Task.Delay(80);
                if (EsSesionVigente(generacion, uid) && Shell.Current is not null)
                {
                    await Shell.Current.GoToAsync("..", animate: false);
                }
            }
            else
            {
                var mensajeError = _gastoServicio.UltimoError ?? "No se pudo registrar el gasto. Intenta nuevamente.";
                if (mensajeError.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                    mensajeError.Contains("sesión", StringComparison.OrdinalIgnoreCase))
                {
                    mensajeError = "Tu sesión expiró, inicia sesión de nuevo.";
                }
                MostrarError(mensajeError);
            }
        }
        finally
        {
            _navegando = false;
        }
    }

    private void MostrarError(string mensaje)
    {
        LblError.Text = mensaje;
        ErrorBorder.IsVisible = true;
    }

    private async void OnIrAScanitClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;
        await Shell.Current.GoToAsync(Rutas.RutaScanit, animate: false);
    }

    private async void OnVolverClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;
        await Task.Delay(50);
        await Shell.Current.GoToAsync("..", animate: false);
    }
}
