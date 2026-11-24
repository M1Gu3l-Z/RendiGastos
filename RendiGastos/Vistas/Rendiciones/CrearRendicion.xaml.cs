using Microsoft.Maui.Controls.Shapes;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Servicios.Gastos;
using RendiGastos.Servicios.Rendiciones;

namespace RendiGastos.Vistas.Rendiciones;

public partial class CrearRendicion : ContentPage
{
    private readonly IRendicionServicio _rendicionServicio;
    private readonly IGastoServicio _gastoServicio;
    private readonly HashSet<string> _gastosSeleccionadosIds = new(StringComparer.OrdinalIgnoreCase);
    private List<Gasto> _gastosDisponibles = new();
    private bool _navegando = false;

    public CrearRendicion(IRendicionServicio rendicionServicio, IGastoServicio gastoServicio)
    {
        InitializeComponent();
        _rendicionServicio = rendicionServicio ?? throw new ArgumentNullException(nameof(rendicionServicio));
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _navegando = false;
        TxtTitulo.Text = string.Empty;
        TxtDescripcion.Text = string.Empty;
        ErrorBorder.IsVisible = false;
        _gastosSeleccionadosIds.Clear();

        OcultarTeclado();
        await CargarGastosDisponiblesAsync();
    }

    private async Task CargarGastosDisponiblesAsync()
    {
        try
        {
            var todos = (await _gastoServicio.ObtenerGastosAsync()).ToList();
            _gastosDisponibles = todos
                .Where(g => string.IsNullOrWhiteSpace(g.RendicionId) &&
                            !string.Equals(g.Estado, "Rechazado", StringComparison.OrdinalIgnoreCase))
                .ToList();

            ContenedorGastosSeleccionables.Children.Clear();

            if (_gastosDisponibles.Count == 0)
            {
                ContenedorGastosSeleccionables.Children.Add(new Label
                {
                    Text = "No hay gastos pendientes sin asignar. Puedes crear la rendición en blanco o escanear comprobantes primero.",
                    FontSize = 12,
                    TextColor = Color.FromArgb("#6B8290"),
                    HorizontalTextAlignment = TextAlignment.Center,
                    Margin = new Thickness(4, 6)
                });
                ActualizarResumenSeleccion();
                return;
            }

            foreach (var gasto in _gastosDisponibles)
            {
                _gastosSeleccionadosIds.Add(gasto.Id);

                var fila = new Border
                {
                    BackgroundColor = Color.FromArgb("#FFFFFF"),
                    Stroke = Color.FromArgb("#D7E7EE"),
                    StrokeThickness = 1,
                    StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(12) },
                    Padding = new Thickness(10, 8)
                };

                var grid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitionCollection
                    {
                        new ColumnDefinition { Width = GridLength.Auto },
                        new ColumnDefinition { Width = GridLength.Star },
                        new ColumnDefinition { Width = GridLength.Auto }
                    },
                    ColumnSpacing = 8
                };

                var chk = new CheckBox
                {
                    IsChecked = true,
                    Color = Color.FromArgb("#1995C9"),
                    VerticalOptions = LayoutOptions.Center
                };
                string idCapturado = gasto.Id;
                chk.CheckedChanged += (_, args) =>
                {
                    if (args.Value)
                        _gastosSeleccionadosIds.Add(idCapturado);
                    else
                        _gastosSeleccionadosIds.Remove(idCapturado);

                    ActualizarResumenSeleccion();
                };
                Grid.SetColumn(chk, 0);

                var infoStack = new VerticalStackLayout
                {
                    VerticalOptions = LayoutOptions.Center,
                    Spacing = 1
                };
                infoStack.Children.Add(new Label
                {
                    Text = gasto.Descripcion,
                    FontSize = 13,
                    FontAttributes = FontAttributes.Bold,
                    TextColor = Color.FromArgb("#173847"),
                    LineBreakMode = LineBreakMode.TailTruncation
                });
                infoStack.Children.Add(new Label
                {
                    Text = $"{gasto.Fecha:dd/MM/yyyy} · {gasto.Categoria?.Nombre ?? "General"}",
                    FontSize = 11,
                    TextColor = Color.FromArgb("#6B8290")
                });
                Grid.SetColumn(infoStack, 1);

                var lblMonto = new Label
                {
                    Text = $"S/ {gasto.Monto:N2}",
                    FontSize = 13.5,
                    FontAttributes = FontAttributes.Bold,
                    TextColor = Color.FromArgb("#1995C9"),
                    VerticalOptions = LayoutOptions.Center
                };
                Grid.SetColumn(lblMonto, 2);

                grid.Children.Add(chk);
                grid.Children.Add(infoStack);
                grid.Children.Add(lblMonto);
                fila.Content = grid;

                ContenedorGastosSeleccionables.Children.Add(fila);
            }

            ActualizarResumenSeleccion();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error cargando gastos para rendición: {ex.Message}");
        }
    }

    private void ActualizarResumenSeleccion()
    {
        var seleccionados = _gastosDisponibles.Where(g => _gastosSeleccionadosIds.Contains(g.Id)).ToList();
        decimal total = seleccionados.Sum(g => g.Monto);
        LblResumenSeleccion.Text = $"S/ {total:N2} ({seleccionados.Count})";
    }

    private void OcultarTeclado()
    {
        TxtTitulo.Unfocus();
        TxtDescripcion.Unfocus();
    }

    private void MostrarError(string mensaje)
    {
        LblError.Text = mensaje;
        ErrorBorder.IsVisible = true;
    }

    private Task GuardarRendicionConEstadoAsync(string estado)
    {
        return ProcesarGuardadoAsync(estado);
    }

    private async Task ProcesarGuardadoAsync(string estado)
    {
        if (_navegando) return;

        OcultarTeclado();

        string titulo = TxtTitulo.Text?.Trim() ?? string.Empty;
        string descripcion = TxtDescripcion.Text?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(titulo))
        {
            MostrarError("Por favor ingresa un título para la rendición.");
            return;
        }

        _navegando = true;

        var seleccionados = _gastosDisponibles.Where(g => _gastosSeleccionadosIds.Contains(g.Id)).ToList();
        decimal total = seleccionados.Sum(g => g.Monto);

        var nuevaRendicion = new Rendicion
        {
            Id = Guid.NewGuid().ToString("N"),
            Titulo = titulo,
            Descripcion = string.IsNullOrWhiteSpace(descripcion) ? "Informe corporativo de gastos" : descripcion,
            FechaCreacion = DateTime.Now,
            FechaEnvio = estado == "Enviada" ? DateTime.Now : null,
            Estado = estado,
            Total = total,
            CantidadGastos = seleccionados.Count,
            GastosIds = seleccionados.Select(g => g.Id).ToList()
        };

        bool guardado = await _rendicionServicio.CrearRendicionAsync(nuevaRendicion);

        if (guardado)
        {
            // Sincronizar los gastos seleccionados con el ID de la rendición
            foreach (var gasto in seleccionados)
            {
                gasto.RendicionId = nuevaRendicion.Id;
                if (estado == "Enviada" && string.Equals(gasto.Estado, "Pendiente", StringComparison.OrdinalIgnoreCase))
                {
                    gasto.Estado = "Aprobado";
                }
                await _gastoServicio.GuardarGastoAsync(gasto);
            }

            await DisplayAlert(
                "Rendición registrada",
                $"Se guardó \"{titulo}\" ({seleccionados.Count} comprobantes · S/ {total:N2}) en estado {estado}.",
                "Aceptar");

            await Task.Delay(80);
            await Shell.Current.GoToAsync("..", animate: false);
        }
        else
        {
            MostrarError(_rendicionServicio.UltimoError ?? "No se pudo registrar la rendición. Intenta nuevamente.");
            _navegando = false;
        }
    }

    private async void OnGuardarBorradorClicked(object? sender, EventArgs e) => await GuardarRendicionConEstadoAsync("Borrador");

    private async void OnEnviarRendicionClicked(object? sender, EventArgs e) => await GuardarRendicionConEstadoAsync("Enviada");

    private async void OnVolverClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;

        OcultarTeclado();
        await Task.Delay(50);
        await Shell.Current.GoToAsync("..", animate: false);
    }
}
