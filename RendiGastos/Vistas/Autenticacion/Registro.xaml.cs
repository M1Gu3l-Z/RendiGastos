using RendiGastos.Modelos.Usuario;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;

namespace RendiGastos.Vistas.Autenticacion;

public partial class Registro : ContentPage
{
    private bool _navegando = false;
    private readonly IAutenticacionServicio _autenticacionServicio;

    public Registro(IAutenticacionServicio autenticacionServicio)
    {
        InitializeComponent();
        _autenticacionServicio = autenticacionServicio ?? throw new ArgumentNullException(nameof(autenticacionServicio));

        Shell.SetNavBarIsVisible(this, false);
        Shell.SetTabBarIsVisible(this, false);

        FormularioContainer.Opacity = 0;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _navegando = false;

        // Limpieza de campos al entrar para una experiencia fresca
        TxtNombre.Text = string.Empty;
        TxtEmail.Text = string.Empty;
        TxtPassword.Text = string.Empty;
        ErrorBorder.IsVisible = false;

        TxtPassword.IsPassword = true;
        LblMostrar.Text = "Mostrar";

        // Evitar que el teclado suba automáticamente
        CerrarTeclado();

        try
        {
            FormularioContainer.CancelAnimations();
            await FormularioContainer.FadeTo(1, 220, Easing.CubicOut);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error en Registro OnAppearing: {ex}");
            FormularioContainer.Opacity = 1;
        }
    }

    private void CerrarTeclado()
    {
        TxtNombre.Unfocus();
        TxtEmail.Unfocus();
        TxtPassword.Unfocus();
    }

    private void MostrarError(string mensaje)
    {
        LblError.Text = mensaje;
        ErrorBorder.IsVisible = true;
    }

    // ---------- Teclado y contraseña ----------

    private void OnNombreCompleted(object? sender, EventArgs e) => TxtEmail.Focus();

    private void OnEmailCompleted(object? sender, EventArgs e) => TxtPassword.Focus();

    private void OnPasswordCompleted(object? sender, EventArgs e) => OnRegistrarseClicked(sender!, e);

    private void OnTogglePasswordTapped(object? sender, TappedEventArgs e)
    {
        TxtPassword.IsPassword = !TxtPassword.IsPassword;
        LblMostrar.Text = TxtPassword.IsPassword ? "Mostrar" : "Ocultar";
    }

    // ---------- Acciones ----------

    private async void OnRegistrarseClicked(object sender, EventArgs e)
    {
        if (_navegando) return;

        CerrarTeclado();
        ErrorBorder.IsVisible = false;

        string nombre = TxtNombre.Text?.Trim() ?? string.Empty;
        string email = TxtEmail.Text?.Trim() ?? string.Empty;
        string password = TxtPassword.Text?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(nombre) || string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            MostrarError("Por favor completa todos los campos.");
            return;
        }

        if (!EsCorreoValido(email))
        {
            MostrarError("Ingresa un correo corporativo válido.");
            return;
        }

        if (password.Length < 6)
        {
            MostrarError("La contraseña debe tener al menos 6 caracteres.");
            return;
        }

        _navegando = true;

        try
        {
            var nuevoUsuario = new Usuario
            {
                Nombre = nombre,
                Correo = email
            };

            bool registrado = await _autenticacionServicio.RegistrarUsuarioAsync(nuevoUsuario, password);

            if (registrado)
            {
                await DisplayAlert("Cuenta creada", $"Bienvenido {nombre}, tu cuenta ha sido creada exitosamente. Ahora puedes iniciar sesión.", "Iniciar sesión");
                await Task.Delay(100);

                FormularioContainer.CancelAnimations();
                await FormularioContainer.FadeTo(0, 180, Easing.CubicIn);
                await Shell.Current.GoToAsync(Rutas.RutaLogin);
            }
            else
            {
                MostrarError("No se pudo crear la cuenta. Verifica tus datos o intenta con otro correo.");
                _navegando = false;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al registrar: {ex}");
            MostrarError("Ocurrió un error durante el registro. Intenta nuevamente.");
            _navegando = false;
        }
    }

    // Más estricta que "contiene @ y ." (rechaza "@.", "a@b.", espacios, etc.)
    private static bool EsCorreoValido(string correo)
    {
        if (correo.Contains(' ')) return false;

        int arroba = correo.IndexOf('@');
        if (arroba <= 0 || arroba != correo.LastIndexOf('@')) return false;

        string dominio = correo[(arroba + 1)..];
        int punto = dominio.LastIndexOf('.');
        return punto > 0 && punto < dominio.Length - 1;
    }

    private async void OnVolverLoginClicked(object sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;

        CerrarTeclado();
        await Task.Delay(50);

        try
        {
            FormularioContainer.CancelAnimations();
            await FormularioContainer.FadeTo(0, 180, Easing.CubicIn);

            await Shell.Current.GoToAsync(Rutas.RutaLogin);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al volver a Login: {ex}");
            _navegando = false;
            FormularioContainer.Opacity = 1;
        }
    }
}