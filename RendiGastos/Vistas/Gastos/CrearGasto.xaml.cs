using System.Globalization;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;

namespace RendiGastos.Vistas.Gastos;

public partial class CrearGasto : ContentPage
{
    private readonly IGastoServicio _gastoServicio;
    private readonly IAutenticacionServicio _autenticacion;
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
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _navegando = false;
        ErrorBorder.IsVisible = false;

        PkTipoComprobante.ItemsSource = TiposComprobante;
        PkTipoComprobante.SelectedIndex = 0;

        PkEstado.ItemsSource = new List<string> { "Pendiente", "Aprobado", "Rechazado" };
        PkEstado.SelectedIndex = 0;

        await CargarCategoriasAsync();

        // Sincronizar si proviene de Scanit 2.0
        if (_gastoServicio.BorradorScanit is not null)
        {
            _borradorCargado = _gastoServicio.BorradorScanit;
            _gastoServicio.BorradorScanit = null;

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
            _borradorCargado = null;
            BannerScanit.IsVisible = false;
            TxtDescripcion.Text = string.Empty;
            TxtMonto.Text = string.Empty;
            TxtRuc.Text = string.Empty;
            TxtSerieNumero.Text = string.Empty;
            DpFecha.Date = DateTime.Today;

            // Aplicar preferencias del usuario como valores iniciales (solo gasto nuevo, sin borrador Scanit)
            AplicarPreferenciasUsuario();
        }
    }

    private void AplicarPreferenciasUsuario()
    {
        var uid = _autenticacion.ObtenerUidActual();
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

    private async Task CargarCategoriasAsync()
    {
        try
        {
            _categorias = (await _gastoServicio.ObtenerCategoriasAsync()).ToList();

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
            Estado = PkEstado.SelectedItem?.ToString() ?? "Pendiente",
            CategoriaGastoId = categoriaSeleccionada.Id,
            Categoria = categoriaSeleccionada,
            ComprobanteId = comprobante.Id,
            Comprobante = comprobante,
            OrigenScanit = _borradorCargado?.OrigenScanit ?? false
        };

        bool guardado = await _gastoServicio.GuardarGastoAsync(nuevoGasto);

        if (guardado)
        {
            await DisplayAlert("Éxito", "Gasto registrado correctamente en RendiGastos.", "Aceptar");
            await Task.Delay(80);
            await Shell.Current.GoToAsync("..", animate: false);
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
