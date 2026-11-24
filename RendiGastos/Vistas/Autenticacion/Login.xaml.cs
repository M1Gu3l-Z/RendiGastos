using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;

namespace RendiGastos.Vistas.Autenticacion;

public partial class Login : ContentPage
{
    private const string ClaveUsuarioRecordado = "usuario_recordado";

    private static bool _splashMostrado = false;
    private bool _navegando = false;
    private readonly IAutenticacionServicio _autenticacionServicio;

    public Login(IAutenticacionServicio autenticacionServicio)
    {
        InitializeComponent();
        _autenticacionServicio = autenticacionServicio ?? throw new ArgumentNullException(nameof(autenticacionServicio));

        if (!_splashMostrado)
        {
            SplashOverlay.IsVisible = true;
            SplashOverlay.InputTransparent = false;
            SplashOverlay.Opacity = 1;
            SplashLogoContainer.Opacity = 0;
            SplashLogoContainer.Scale = 0.85;
        }
        else
        {
            SplashOverlay.IsVisible = false;
            SplashOverlay.InputTransparent = true;
        }

        // Siempre visible para evitar pop-in tardío
        FormularioContainer.Opacity = 1;

        string guardado = Preferences.Get(ClaveUsuarioRecordado, string.Empty);
        if (!string.IsNullOrEmpty(guardado))
        {
            TxtEmail.Text = guardado;
            ChkRecordarme.IsChecked = true;
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _navegando = false;

        if (Shell.Current is not null)
        {
            Shell.Current.FlyoutIsPresented = false;
        }

        // Asegurar que el formulario esté 100% visible sin parpadeos
        FormularioContainer.Opacity = 1;

        TxtPassword.Text = string.Empty;
        if (ChkRecordarme?.IsChecked != true)
        {
            TxtEmail.Text = string.Empty;
        }
        ErrorBorder.IsVisible = false;

        TxtPassword.IsPassword = true;
        LblMostrar.Text = "Mostrar";

        TxtEmail.Unfocus();
        TxtPassword.Unfocus();

        if (!_splashMostrado)
        {
            _splashMostrado = true;
            await EjecutarSplashInicialAsync();
        }
    }

    private async Task EjecutarSplashInicialAsync()
    {
        await Task.WhenAll(
            SplashLogoContainer.FadeTo(1, 400, Easing.CubicOut),
            SplashLogoContainer.ScaleTo(1.0, 400, Easing.CubicOut)
        );

        // Si el usuario marcó "Recordarme" previamente, intentar restaurar sesión activa
        if (ChkRecordarme.IsChecked)
        {
            var sesionRestaurada = await _autenticacionServicio.RestaurarSesionAsync();
            if (sesionRestaurada is not null && Shell.Current is not null)
            {
                SplashOverlay.IsVisible = false;
                SplashOverlay.InputTransparent = true;
                await Shell.Current.GoToAsync(Rutas.RutaInicio, animate: false);
                return;
            }
        }

        await Task.Delay(350);

        await SplashOverlay.FadeTo(0, 250, Easing.CubicIn);
        SplashOverlay.IsVisible = false;
        SplashOverlay.InputTransparent = true;
    }

    private async Task OcultarTecladoAsync()
    {
        TxtEmail.Unfocus();
        TxtPassword.Unfocus();

        if (TxtEmail.IsSoftInputShowing() || TxtPassword.IsSoftInputShowing())
        {
            await Task.WhenAll(
                TxtEmail.HideSoftInputAsync(CancellationToken.None),
                TxtPassword.HideSoftInputAsync(CancellationToken.None));
            await Task.Delay(120);
        }
    }

    private void OnEmailCompleted(object? sender, EventArgs e) => TxtPassword.Focus();

    private void OnPasswordCompleted(object? sender, EventArgs e) => OnIngresarClicked(sender!, e);

    private void OnTogglePasswordTapped(object? sender, TappedEventArgs e)
    {
        TxtPassword.IsPassword = !TxtPassword.IsPassword;
        LblMostrar.Text = TxtPassword.IsPassword ? "Mostrar" : "Ocultar";
    }

    private async void OnIngresarClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;

        string usuario = TxtEmail.Text?.Trim() ?? string.Empty;
        string clave = TxtPassword.Text?.Trim() ?? string.Empty;

        ErrorBorder.IsVisible = false;

        if (string.IsNullOrWhiteSpace(usuario) || string.IsNullOrWhiteSpace(clave))
        {
            MostrarError("Por favor completa todos los campos.");
            return;
        }

        _navegando = true;

        try
        {
            // Ocultar teclado antes de la transición
            await OcultarTecladoAsync();

            // Autenticación real con Firebase
            var sesion = await _autenticacionServicio.IniciarSesionAsync(usuario, clave);

            if (sesion is null)
            {
                MostrarError("Usuario o contraseña incorrectos.");
                _navegando = false;
                return;
            }

            if (ChkRecordarme.IsChecked)
                Preferences.Set(ClaveUsuarioRecordado, usuario);
            else
                Preferences.Remove(ClaveUsuarioRecordado);

            // Navegación inmediata: nada de FadeTo(0) que deja la pantalla en blanco
            await Shell.Current.GoToAsync(Rutas.RutaInicio, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al entrar a Inicio: {ex.Message}");
            MostrarError("Ocurrió un error al iniciar sesión. Intenta nuevamente.");
            _navegando = false;
        }
    }

    private void MostrarError(string mensaje)
    {
        LblError.Text = mensaje;
        ErrorBorder.IsVisible = true;
    }

    private async void OnIrARecuperarClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;

        await OcultarTecladoAsync();
        await Shell.Current.GoToAsync(Rutas.RecuperarPassword, animate: false);
    }

    private async void OnIrARegistroClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;

        await OcultarTecladoAsync();
        await Shell.Current.GoToAsync(Rutas.Registro, animate: false);
    }
}
