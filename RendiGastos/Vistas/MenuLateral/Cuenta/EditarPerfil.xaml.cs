using RendiGastos.Servicios.Autenticacion;

namespace RendiGastos.Vistas.MenuLateral.Cuenta;

public partial class EditarPerfil : ContentPage
{
    private readonly IAutenticacionServicio _servicio;
    private bool _ocupado;
    private string _nombreOriginal = string.Empty;

    public EditarPerfil(IAutenticacionServicio servicio)
    {
        InitializeComponent();
        _servicio = servicio;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            var perfil = await _servicio.ObtenerPerfilAsync();
            if (perfil is not null)
            {
                var nombre = (perfil.NombreCompleto ?? string.Empty).Trim();
                var correo = (perfil.Correo ?? string.Empty).Trim();
                _nombreOriginal = nombre;

                LblCorreo.Text = correo;
                TxtNombre.Text = nombre;

                LblNombreTarjeta.Text = !string.IsNullOrWhiteSpace(nombre) ? nombre : correo;
                LblCorreoTarjeta.Text = correo;

                var inicial = !string.IsNullOrWhiteSpace(nombre)
                    ? nombre[0].ToString().ToUpperInvariant()
                    : (!string.IsNullOrWhiteSpace(correo) ? correo[0].ToString().ToUpperInvariant() : string.Empty);
                LblIniciales.Text = inicial;
            }
            else
            {
                _nombreOriginal = string.Empty;
                LblCorreo.Text = string.Empty;
                TxtNombre.Text = string.Empty;
                LblNombreTarjeta.Text = string.Empty;
                LblCorreoTarjeta.Text = string.Empty;
                LblIniciales.Text = string.Empty;
            }
        }
        catch
        {
            await DisplayAlertAsync("Perfil", "No se pudo cargar el perfil. Vuelve a intentarlo.", "Aceptar");
        }
    }

    private async void OnGuardarClicked(object? sender, EventArgs e)
    {
        if (_ocupado) return;

        var nombre = TxtNombre.Text?.Trim() ?? string.Empty;
        if (nombre.Length < 2 || nombre.Length > 100 || nombre.Any(char.IsControl))
        {
            await DisplayAlertAsync("Nombre inválido", "Ingresa un nombre entre 2 y 100 caracteres.", "Aceptar");
            return;
        }

        if (string.Equals(nombre, _nombreOriginal, StringComparison.Ordinal))
        {
            await DisplayAlertAsync("Sin cambios", "No se realizaron cambios en tu nombre.", "Aceptar");
            return;
        }

        _ocupado = true;
        BtnGuardar.IsEnabled = false;
        BtnVolver.IsEnabled = false;
        TxtNombre.IsEnabled = false;

        try
        {
            var resultado = await _servicio.ActualizarNombreAsync(nombre);
            await DisplayAlertAsync(resultado.exito ? "Perfil actualizado" : "No se pudo guardar", resultado.mensaje, "Aceptar");
            if (resultado.exito)
            {
                _nombreOriginal = nombre;
                LblNombreTarjeta.Text = nombre;
                LblIniciales.Text = nombre[0].ToString().ToUpperInvariant();
                await Navigation.PopAsync();
            }
        }
        catch
        {
            await DisplayAlertAsync("Perfil", "No se pudo completar el guardado. Intenta nuevamente.", "Aceptar");
        }
        finally
        {
            _ocupado = false;
            BtnGuardar.IsEnabled = true;
            BtnVolver.IsEnabled = true;
            TxtNombre.IsEnabled = true;
        }
    }

    private async void OnVolverClicked(object? sender, EventArgs e)
    {
        if (_ocupado) return;
        await Navigation.PopAsync();
    }
}