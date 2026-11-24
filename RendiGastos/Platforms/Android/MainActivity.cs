using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using AndroidX.Core.View;
using RendiGastos.Scanit.Servicios;

namespace RendiGastos
{
    [Activity(
        Theme = "@style/Maui.SplashTheme",
        MainLauncher = true,
        HardwareAccelerated = true,
        LaunchMode = LaunchMode.SingleTop,
        ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation,
        WindowSoftInputMode = SoftInput.AdjustResize)]
    public class MainActivity : MauiAppCompatActivity
    {
        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            if (Window != null)
            {
                Window.SetFlags(WindowManagerFlags.HardwareAccelerated, WindowManagerFlags.HardwareAccelerated);

                var statusBarColor = Android.Graphics.Color.ParseColor("#F4F7FB");
                Window.SetStatusBarColor(statusBarColor);
                Window.DecorView?.SetBackgroundColor(statusBarColor);

                var windowInsetsController = WindowCompat.GetInsetsController(Window, Window.DecorView);
                if (windowInsetsController != null)
                {
                    windowInsetsController.AppearanceLightStatusBars = true;
                }
            }
        }

        protected override void OnPostCreate(Bundle? savedInstanceState)
        {
            try
            {
                base.OnPostCreate(savedInstanceState);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Window was already created", StringComparison.OrdinalIgnoreCase))
            {
                // En dispositivos Android/Lenovo ZUI que vuelven a invocar onPostCreate al reanudar MainActivity
                // tras cerrar el escáner nativo de Google ML Kit, MAUI intenta marcar la ventana como creada por segunda vez.
                // Ignorar esta excepción evita que la aplicación se detenga tras escanear.
            }
        }

        protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
        {
            base.OnActivityResult(requestCode, resultCode, data);
            DocumentScannerActivityBridge.HandleActivityResult(requestCode, resultCode, data);
        }
    }
}
