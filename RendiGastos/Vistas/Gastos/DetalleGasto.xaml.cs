using RendiGastos.Modelos.Gastos;
using RendiGastos.Servicios.Gastos;

namespace RendiGastos.Vistas.Gastos;

[QueryProperty(nameof(GastoId), "id")]
public partial class DetalleGasto : ContentPage
{
    private readonly IGastoServicio _gastoServicio;
    private Gasto? _gastoActual;

    public string? GastoId { get; set; }

    public DetalleGasto(IGastoServicio gastoServicio)
    {
        InitializeComponent();
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        var id = GastoId;
        if (string.IsNullOrWhiteSpace(id))
        {
            var url = Shell.Current?.CurrentState?.Location?.ToString() ?? string.Empty;
            id = ExtraerIdDeUrl(url);
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            BorderNoEncontrado.IsVisible = true;
            CardPrincipal.IsVisible = false;
            CardDetalles.IsVisible = false;
            return;
        }

        await CargarDetalleAsync(id);
    }

    private static string? ExtraerIdDeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var match = System.Text.RegularExpressions.Regex.Match(url, @"[?&]id=([^&?]+)");
        return match.Success ? match.Groups[1].Value : null;
    }

    private async Task CargarDetalleAsync(string id)
    {
        try
        {
            var gasto = await _gastoServicio.ObtenerGastoPorIdAsync(id);

            if (gasto is null)
            {
                BorderNoEncontrado.IsVisible = true;
                CardPrincipal.IsVisible = false;
                CardDetalles.IsVisible = false;
                return;
            }

            _gastoActual = gasto;

            string simbolo = !string.IsNullOrWhiteSpace(gasto.SimboloMoneda) ? gasto.SimboloMoneda : "S/";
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

            CardPrincipal.IsVisible = true;
            CardDetalles.IsVisible = true;
            BorderNoEncontrado.IsVisible = false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar detalle: {ex.Message}");
            BorderNoEncontrado.IsVisible = true;
            CardPrincipal.IsVisible = false;
            CardDetalles.IsVisible = false;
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
        else
        {
            BorderEstado.BackgroundColor = Color.FromArgb("#FEF3C7");
            BorderEstado.Stroke = Color.FromArgb("#F59E0B");
            LblEstado.TextColor = Color.FromArgb("#B45309");
        }
    }

    private async Task CambiarEstadoAsync(string nuevoEstado)
    {
        if (_gastoActual is null)
            return;

        _gastoActual.Estado = nuevoEstado;
        var guardado = await _gastoServicio.GuardarGastoAsync(_gastoActual);
        if (guardado)
        {
            LblEstado.Text = nuevoEstado;
            ActualizarColorEstado(nuevoEstado);
        }
    }

    private async void OnMarcarPendienteClicked(object? sender, EventArgs e) => await CambiarEstadoAsync("Pendiente");
    private async void OnMarcarAprobadoClicked(object? sender, EventArgs e) => await CambiarEstadoAsync("Aprobado");
    private async void OnMarcarRechazadoClicked(object? sender, EventArgs e) => await CambiarEstadoAsync("Rechazado");

    private async void OnEliminarClicked(object? sender, EventArgs e)
    {
        if (_gastoActual is null || string.IsNullOrWhiteSpace(_gastoActual.Id))
            return;

        bool confirmar = await DisplayAlert(
            "Eliminar gasto",
            $"¿Deseas eliminar el gasto \"{_gastoActual.Descripcion}\"?",
            "Sí, eliminar",
            "Cancelar");

        if (!confirmar)
            return;

        bool eliminado = await _gastoServicio.EliminarGastoAsync(_gastoActual.Id);
        if (eliminado)
        {
            await Shell.Current.GoToAsync("..", animate: false);
        }
        else
        {
            string mensajeError = _gastoServicio.UltimoError ?? "No se pudo eliminar el gasto.";
            await DisplayAlert("Error", mensajeError, "Aceptar");
        }
    }

    private async void OnVolverClicked(object? sender, EventArgs e)
    {
        await Shell.Current.GoToAsync("..", animate: false);
    }
}
