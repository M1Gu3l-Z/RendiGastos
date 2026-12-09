using Microsoft.Extensions.Logging;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.BaseDatos;
using RendiGastos.Servicios.Gastos;
using RendiGastos.Servicios.Rendiciones;
using RendiGastos.Scanit.Extensiones;
using RendiGastos.Vistas.Access;
using RendiGastos.Vistas.Autenticacion;
using RendiGastos.Vistas.Gastos;
using RendiGastos.Vistas.Rendiciones;
using RendiGastos.Vistas.Scanit;

namespace RendiGastos
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
            var builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                    fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
                });

            // SQLite para almacenar todos los datos locales (Gastos, Comprobantes, Categorías, Rendiciones y Sesión Local)
            // y Firebase Auth exclusivamente para la autenticación de usuarios.
            builder.Services.AddSingleton<SqliteServicio>();
            builder.Services.AddSingleton<IAutenticacionOfflineServicio, AutenticacionOfflineServicio>();
            builder.Services.AddSingleton<IAutenticacionServicio>(serviceProvider =>
                new AutenticacionServicio(
                    serviceProvider.GetRequiredService<SqliteServicio>(),
                    autenticacionOffline: serviceProvider.GetRequiredService<IAutenticacionOfflineServicio>()));
            builder.Services.AddSingleton<AlmacenamientoComprobantesServicio>();
            builder.Services.AddSingleton<IGastoServicio, GastoServicio>();
            builder.Services.AddSingleton<IRendicionServicio, RendicionServicio>();
            builder.Services.AddSingleton<IRendicionPdfServicio, RendicionPdfServicio>();

            builder.UseOcrScanner(options =>
            {
                options.DefaultCountryCode = "PE";
                options.PreferredLanguage = "es-ES";
                options.ConfidenceThreshold = 0.75;
                options.Preprocessing.MaxLongEdgePx = 2000;
            });

#if ANDROID
            // Evitar que el Shadow de MAUI dibuje un Canvas por software o proyecte contornos rectangulares en Android
            Microsoft.Maui.Handlers.ViewHandler.ViewMapper.ModifyMapping(nameof(IView.Shadow), (handler, view, _) =>
            {
                if (handler.PlatformView is Android.Views.View platformView)
                {
                    AndroidX.Core.View.ViewCompat.SetElevation(platformView, 0f);
                    platformView.StateListAnimator = null;
                }
            });

            Microsoft.Maui.Handlers.ButtonHandler.Mapper.AppendToMapping("SinSombraBoton", (handler, _) =>
            {
                handler.PlatformView.Elevation = 0f;
                handler.PlatformView.StateListAnimator = null;
            });

            Microsoft.Maui.Handlers.EntryHandler.Mapper.AppendToMapping("SinBordeNativo", (handler, _) =>
            {
                handler.PlatformView.Background = null;
                handler.PlatformView.SetBackgroundColor(Android.Graphics.Color.Transparent);
                handler.PlatformView.BackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(Android.Graphics.Color.Transparent);
                handler.PlatformView.SetPadding(0, 0, 0, 0);
            });

            Microsoft.Maui.Handlers.EditorHandler.Mapper.AppendToMapping("SinBordeNativo", (handler, _) =>
            {
                handler.PlatformView.Background = null;
                handler.PlatformView.SetBackgroundColor(Android.Graphics.Color.Transparent);
                handler.PlatformView.BackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(Android.Graphics.Color.Transparent);
            });

            Microsoft.Maui.Handlers.DatePickerHandler.Mapper.AppendToMapping("SinBordeNativo", (handler, _) =>
            {
                handler.PlatformView.Background = null;
                handler.PlatformView.SetBackgroundColor(Android.Graphics.Color.Transparent);
                handler.PlatformView.BackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(Android.Graphics.Color.Transparent);
                handler.PlatformView.SetPadding(0, 0, 0, 0);
            });

            Microsoft.Maui.Handlers.PickerHandler.Mapper.AppendToMapping("SinBordeNativo", (handler, _) =>
            {
                handler.PlatformView.Background = null;
                handler.PlatformView.SetBackgroundColor(Android.Graphics.Color.Transparent);
                handler.PlatformView.BackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(Android.Graphics.Color.Transparent);
                handler.PlatformView.SetPadding(0, 0, 0, 0);
            });
#elif WINDOWS
            Microsoft.Maui.Handlers.ViewHandler.ViewMapper.ModifyMapping(nameof(IView.Shadow), (_, _, _) => { });

            Microsoft.Maui.Handlers.EntryHandler.Mapper.AppendToMapping("SinBordeNativo", (handler, _) =>
            {
                handler.PlatformView.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
                handler.PlatformView.Background = null;
            });

            Microsoft.Maui.Handlers.EditorHandler.Mapper.AppendToMapping("SinBordeNativo", (handler, _) =>
            {
                handler.PlatformView.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
                handler.PlatformView.Background = null;
            });

            Microsoft.Maui.Handlers.DatePickerHandler.Mapper.AppendToMapping("SinBordeNativo", (handler, _) =>
            {
                handler.PlatformView.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
                handler.PlatformView.Background = null;
            });

            Microsoft.Maui.Handlers.PickerHandler.Mapper.AppendToMapping("SinBordeNativo", (handler, _) =>
            {
                handler.PlatformView.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
                handler.PlatformView.Background = null;
            });
#endif

            // Registrar páginas para resolución por DI (Shell usa DataTemplate)
            builder.Services.AddTransient<Inicio>();
            builder.Services.AddTransient<Gastos>();
            builder.Services.AddTransient<CrearGasto>();
            builder.Services.AddTransient<DetalleGasto>();
            builder.Services.AddTransient<VisorComprobante>();
            builder.Services.AddTransient<Rendiciones>();
            builder.Services.AddTransient<CrearRendicion>();
            builder.Services.AddTransient<DetalleRendicion>();
            builder.Services.AddTransient<Login>();
            builder.Services.AddTransient<Registro>();
            builder.Services.AddTransient<RecuperarPassword>();
            builder.Services.AddTransient<RendiGastos.Vistas.Scanit.Scanit>();
            builder.Services.AddTransient<RendiGastos.Vistas.MenuLateral.Ajustes.Configuracion>();
            builder.Services.AddTransient<RendiGastos.Vistas.MenuLateral.Ajustes.AcercaDeRendiGastos>();

#if DEBUG
            builder.Logging.AddDebug();
#endif

            return builder.Build();
        }
    }
}
