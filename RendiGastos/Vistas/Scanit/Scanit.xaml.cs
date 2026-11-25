using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Graphics;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Navegacion;
using RendiGastos.Scanit.Interfaces;
using RendiGastos.Scanit.Modelos;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;

namespace RendiGastos.Vistas.Scanit;

public partial class Scanit : ContentPage
{
    private ScanResult? _scanResult;
    private ReceiptData? _ultimoReceipt;
    private readonly IDocumentScanner _documentScanner;
    private readonly IOcrService _ocrService;
    private readonly IReceiptParser _receiptParser;
    private readonly IGastoServicio _gastoServicio;
    private AutenticacionServicio? _authSuscrito;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private CancellationTokenSource? _operacionCts;
    private readonly object _ctsSync = new();
    private List<CategoriaGasto> _categorias = new();
    private string _monedaPreferida = "PEN";
    private bool _procesando;

    private static readonly Color ColorPrimario = Color.FromArgb("#173847");
    private static readonly Color ColorSecundario = Color.FromArgb("#6B8290");
    private static readonly Color ColorExito = Color.FromArgb("#2DBD73");
    private static readonly Color ColorAdvertencia = Color.FromArgb("#F59E0B");
    private static readonly Color ColorError = Color.FromArgb("#EF4444");

    public Scanit(
        IDocumentScanner documentScanner,
        IOcrService ocrService,
        IReceiptParser receiptParser,
        IGastoServicio gastoServicio)
    {
        InitializeComponent();

        _documentScanner = documentScanner ?? throw new ArgumentNullException(nameof(documentScanner));
        _ocrService = ocrService ?? throw new ArgumentNullException(nameof(ocrService));
        _receiptParser = receiptParser ?? throw new ArgumentNullException(nameof(receiptParser));
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));

        Loaded += OnScanitLoaded;
        Unloaded += OnScanitUnloaded;

        MostrarPanel("inicial");
    }

    private void OnScanitLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnScanitUnloaded(object? sender, EventArgs e)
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
        CancelarOperacionActiva();
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var (generacion, uid) = ObtenerInstantaneaSesion();
            if (generacion != _generacionSesionActual ||
                !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(uid))
            {
                _generacionSesionActual = generacion;
                _uidSesionActual = uid;
                _monedaPreferida = "PEN";
                ActualizarEstiloMoneda();
                LimpiarEstadoActual();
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

    private CancellationTokenSource IniciarOperacionCts()
    {
        CancellationTokenSource nuevo = new();
        CancellationTokenSource? anterior;
        lock (_ctsSync)
        {
            anterior = _operacionCts;
            _operacionCts = nuevo;
        }

        if (anterior is not null)
        {
            try { anterior.Cancel(); } catch { }
            try { anterior.Dispose(); } catch { }
        }

        return nuevo;
    }

    private void FinalizarOperacionCts(CancellationTokenSource cts)
    {
        lock (_ctsSync)
        {
            if (ReferenceEquals(_operacionCts, cts))
            {
                _operacionCts = null;
            }
        }

        try { cts.Dispose(); } catch { }
    }

    private void CancelarOperacionActiva()
    {
        CancellationTokenSource? actual;
        lock (_ctsSync)
        {
            actual = _operacionCts;
        }

        if (actual is not null)
        {
            try { actual.Cancel(); } catch { }
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        SuscribirCambiosSesion();

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            CancelarOperacionActiva();
            _generacionSesionActual = generacion;
            _uidSesionActual = null;
            _monedaPreferida = "PEN";
            ActualizarEstiloMoneda();
            LimpiarEstadoActual();
            return;
        }

        if (generacion != _generacionSesionActual ||
            !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal))
        {
            CancelarOperacionActiva();
            _generacionSesionActual = generacion;
            _uidSesionActual = uid;
            _monedaPreferida = "PEN";
            ActualizarEstiloMoneda();
            LimpiarEstadoActual();
        }

        await CargarCategoriasAsync(generacion, uid!);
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
                PkOcrCategoria.ItemsSource = _categorias.Select(c => c.Nombre).ToList();
                if (PkOcrCategoria.SelectedIndex < 0)
                {
                    PkOcrCategoria.SelectedIndex = 0;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SCANIT] Error cargando categorías: {ex.Message}");
        }
    }

    private void OnAbrirMenuTapped(object? sender, TappedEventArgs e)
    {
        if (Shell.Current is not null)
        {
            Shell.Current.FlyoutIsPresented = true;
        }
    }

    private void OnMonedaPenTapped(object? sender, TappedEventArgs e)
    {
        _monedaPreferida = "PEN";
        ActualizarEstiloMoneda();
    }

    private void OnMonedaUsdTapped(object? sender, TappedEventArgs e)
    {
        _monedaPreferida = "USD";
        ActualizarEstiloMoneda();
    }

    private void ActualizarEstiloMoneda()
    {
        bool esPen = _monedaPreferida == "PEN";

        CardMonedaPen.BackgroundColor = Color.FromArgb(esPen ? "#F0F9FF" : "#FFFFFF");
        CardMonedaPen.Stroke = Color.FromArgb(esPen ? "#1995C9" : "#D7E7EE");
        CardMonedaPen.StrokeThickness = esPen ? 1.5 : 1.0;
        LblEstadoPen.Text = esPen ? "✓ Seleccionada" : "Tocar para elegir";
        LblEstadoPen.TextColor = Color.FromArgb(esPen ? "#1995C9" : "#6B8290");

        CardMonedaUsd.BackgroundColor = Color.FromArgb(!esPen ? "#F0F9FF" : "#FFFFFF");
        CardMonedaUsd.Stroke = Color.FromArgb(!esPen ? "#1995C9" : "#D7E7EE");
        CardMonedaUsd.StrokeThickness = !esPen ? 1.5 : 1.0;
        LblEstadoUsd.Text = !esPen ? "✓ Seleccionada" : "Tocar para elegir";
        LblEstadoUsd.TextColor = Color.FromArgb(!esPen ? "#1995C9" : "#6B8290");
    }

    private void MostrarPanel(string panel)
    {
        PanelInicial.IsVisible = panel == "inicial";
        PanelVistaPrevia.IsVisible = panel == "vistaPrevia";
        PanelProcesando.IsVisible = panel == "procesando";
        PanelResultadoOcr.IsVisible = panel == "resultadoOcr";
        PanelError.IsVisible = panel == "error";
    }

    private void LimpiarSiPerteneceASesionExpirada(long generacionOperacion, string? uidOperacion)
    {
        bool paginaSigueEnOperacion =
            _generacionSesionActual == generacionOperacion &&
            string.Equals(_uidSesionActual, uidOperacion, StringComparison.Ordinal);

        if (paginaSigueEnOperacion || !EsSesionVigente(_generacionSesionActual, _uidSesionActual))
        {
            var (genActual, uidActual) = ObtenerInstantaneaSesion();
            if (!EsSesionVigente(genActual, uidActual))
            {
                _generacionSesionActual = genActual;
                _uidSesionActual = null;
            }
            LimpiarEstadoActual();
        }
    }

    private async void OnTomarFotoClicked(object? sender, EventArgs e)
    {
        if (_procesando)
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarSiPerteneceASesionExpirada(generacion, uid);
            return;
        }

        _procesando = true;
        var cts = IniciarOperacionCts();
        var authConcreto = ObtenerServicioAutenticacion() as AutenticacionServicio ?? AutenticacionServicio.InstanciaActiva;
        Action cancelarPorSesion = () => { try { cts.Cancel(); } catch { } };
        if (authConcreto is not null)
            authConcreto.SesionCambiada += cancelarPorSesion;

        try
        {
            var permissionResult = await _documentScanner.EnsurePermissionsAsync(ScanSource.DocumentScanner);
            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
                return;
            }

            if (!permissionResult.IsSuccess)
            {
                MostrarError(permissionResult.ErrorMessage ?? "Permiso de cámara denegado.");
                return;
            }

            var scanResult = await _documentScanner.ScanFromCameraAsync(cancellationToken: cts.Token);
            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
                return;
            }

            if (!scanResult.IsSuccess)
            {
                if (scanResult.IsCancelled)
                    return;

                MostrarError(scanResult.ErrorMessage ?? "No se pudo escanear el comprobante.");
                return;
            }

            _scanResult = scanResult;
            MostrarVistaPrevia(scanResult);
        }
        catch (OperationCanceledException)
        {
            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SCANIT] Error al tomar foto: {ex}");
            if (EsSesionVigente(generacion, uid))
            {
                MostrarError("No se pudo tomar la fotografía. Verifica los permisos de cámara.");
            }
            else
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
            }
        }
        finally
        {
            if (authConcreto is not null)
                authConcreto.SesionCambiada -= cancelarPorSesion;
            FinalizarOperacionCts(cts);
            _procesando = false;
        }
    }

    private async void OnSeleccionarImagenClicked(object? sender, EventArgs e)
    {
        if (_procesando)
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarSiPerteneceASesionExpirada(generacion, uid);
            return;
        }

        _procesando = true;
        var cts = IniciarOperacionCts();
        var authConcreto = ObtenerServicioAutenticacion() as AutenticacionServicio ?? AutenticacionServicio.InstanciaActiva;
        Action cancelarPorSesion = () => { try { cts.Cancel(); } catch { } };
        if (authConcreto is not null)
            authConcreto.SesionCambiada += cancelarPorSesion;

        try
        {
            var permissionResult = await _documentScanner.EnsurePermissionsAsync(ScanSource.Gallery);
            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
                return;
            }

            if (!permissionResult.IsSuccess)
            {
                MostrarError(permissionResult.ErrorMessage ?? "Permiso de galería denegado.");
                return;
            }

            var scanResult = await _documentScanner.PickFromGalleryAsync(cancellationToken: cts.Token);
            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
                return;
            }

            if (!scanResult.IsSuccess)
            {
                if (scanResult.IsCancelled)
                    return;

                MostrarError(scanResult.ErrorMessage ?? "No se pudo seleccionar la imagen.");
                return;
            }

            _scanResult = scanResult;
            MostrarVistaPrevia(scanResult);
        }
        catch (OperationCanceledException)
        {
            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SCANIT] Error al seleccionar imagen: {ex}");
            if (EsSesionVigente(generacion, uid))
            {
                MostrarError("No se pudo seleccionar la imagen. Inténtalo nuevamente.");
            }
            else
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
            }
        }
        finally
        {
            if (authConcreto is not null)
                authConcreto.SesionCambiada -= cancelarPorSesion;
            FinalizarOperacionCts(cts);
            _procesando = false;
        }
    }

    private async void OnSeleccionarArchivoClicked(object? sender, EventArgs e)
    {
        if (_procesando)
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarSiPerteneceASesionExpirada(generacion, uid);
            return;
        }

        _procesando = true;
        var cts = IniciarOperacionCts();
        var authConcreto = ObtenerServicioAutenticacion() as AutenticacionServicio ?? AutenticacionServicio.InstanciaActiva;
        Action cancelarPorSesion = () => { try { cts.Cancel(); } catch { } };
        if (authConcreto is not null)
            authConcreto.SesionCambiada += cancelarPorSesion;

        try
        {
            var scanResult = await _documentScanner.PickFileAsync(cancellationToken: cts.Token);
            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
                return;
            }

            if (!scanResult.IsSuccess)
            {
                if (scanResult.IsCancelled)
                    return;

                MostrarError(scanResult.ErrorMessage ?? "No se pudo seleccionar el archivo.");
                return;
            }

            _scanResult = scanResult;
            MostrarVistaPrevia(scanResult);
        }
        catch (OperationCanceledException)
        {
            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SCANIT] Error al seleccionar archivo: {ex}");
            if (EsSesionVigente(generacion, uid))
            {
                MostrarError("No se pudo seleccionar el archivo. Inténtalo nuevamente.");
            }
            else
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
            }
        }
        finally
        {
            if (authConcreto is not null)
                authConcreto.SesionCambiada -= cancelarPorSesion;
            FinalizarOperacionCts(cts);
            _procesando = false;
        }
    }

    private void MostrarVistaPrevia(ScanResult scanResult)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(scanResult.ProcessedImagePath) || !File.Exists(scanResult.ProcessedImagePath))
            {
                MostrarError("No se encontró la imagen procesada.");
                return;
            }

            ImgVistaPrevia.Source = ImageSource.FromFile(scanResult.ProcessedImagePath);
            var origenTexto = scanResult.Source switch
            {
                ScanSource.DocumentScanner or ScanSource.Camera => "Capturado desde Cámara",
                ScanSource.Gallery => "Seleccionado de Galería",
                ScanSource.FilePicker => "Importado desde Archivo",
                _ => "Comprobante cargado"
            };
            var dims = scanResult.Width > 0 && scanResult.Height > 0
                ? $" · {scanResult.Width}×{scanResult.Height} px"
                : string.Empty;
            LblInfoImagen.Text = $"{origenTexto}{dims}";

            MostrarPanel("vistaPrevia");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SCANIT] Error al mostrar vista previa: {ex}");
            MostrarError("No se pudo cargar la imagen seleccionada.");
        }
    }

    private async void OnProcesarClicked(object? sender, EventArgs e)
    {
        if (_procesando || _scanResult is null)
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarSiPerteneceASesionExpirada(generacion, uid);
            return;
        }

        var imagenRuta = _scanResult.ProcessedImagePath;
        var monedaOperacion = _monedaPreferida;
        _procesando = true;
        var cts = IniciarOperacionCts();
        var authConcreto = ObtenerServicioAutenticacion() as AutenticacionServicio ?? AutenticacionServicio.InstanciaActiva;
        Action cancelarPorSesion = () => { try { cts.Cancel(); } catch { } };
        if (authConcreto is not null)
            authConcreto.SesionCambiada += cancelarPorSesion;

        try
        {
            MostrarPanel("procesando");

            if (string.IsNullOrWhiteSpace(imagenRuta) || !File.Exists(imagenRuta))
            {
                MostrarError("No se encontró la imagen para procesar.");
                return;
            }

            bool yaPreprocesada = imagenRuta.Contains("scanit_preprocessed", StringComparison.OrdinalIgnoreCase);
            var ocrResult = await _ocrService.RecognizeFromFileAsync(
                imagenRuta,
                preprocess: !yaPreprocesada,
                cancellationToken: cts.Token);

            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
                return;
            }

            if (!ocrResult.IsSuccess)
            {
                MostrarError(ocrResult.ErrorMessage ?? "El reconocimiento OCR falló.");
                return;
            }

            var receiptData = await _receiptParser.ParseAsync(ocrResult, countryCode: "PE", cancellationToken: cts.Token);
            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
                return;
            }

            receiptData.ImagePath = imagenRuta;

            // Si el usuario seleccionó USD como moneda preferida y el OCR no detectó explícitamente S/ con alta confianza
            if (monedaOperacion == "USD" && receiptData.GetFieldConfidence(ReceiptFieldNames.Currency) <= 0.76)
            {
                receiptData.Currency = "USD";
                receiptData.CurrencySymbol = "US$";
            }

            _ultimoReceipt = receiptData;

            if (_categorias.Count == 0)
            {
                await CargarCategoriasAsync(generacion, uid!);
                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarSiPerteneceASesionExpirada(generacion, uid);
                    return;
                }
            }

            MostrarResultadoComprobante(receiptData, ocrResult);
        }
        catch (OperationCanceledException)
        {
            if (EsSesionVigente(generacion, uid))
            {
                MostrarError("El procesamiento fue cancelado.");
            }
            else
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SCANIT] Error durante el procesamiento: {ex}");
            if (EsSesionVigente(generacion, uid))
            {
                MostrarError("Ocurrió un error durante el procesamiento del comprobante.");
            }
            else
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
            }
        }
        finally
        {
            if (authConcreto is not null)
                authConcreto.SesionCambiada -= cancelarPorSesion;
            FinalizarOperacionCts(cts);
            _procesando = false;
        }
    }

    private void MostrarResultadoComprobante(ReceiptData receipt, OcrResult ocrResult)
    {
        // 1. Poblar formulario editable rápido
        string tipoTexto = FormatearTipoDocumento(receipt.DocumentType);
        string emisor = !string.IsNullOrWhiteSpace(receipt.EmitterName)
            ? receipt.EmitterName
            : (receipt.Items.FirstOrDefault()?.Description ?? "Consumo comercial");

        string serieTexto = !string.IsNullOrWhiteSpace(receipt.SeriesAndNumber)
            ? $" ({receipt.SeriesAndNumber})"
            : string.Empty;

        TxtOcrDescripcion.Text = $"{emisor}{serieTexto}";
        LblTituloMontoOcr.Text = $"Importe Total ({receipt.CurrencySymbol}) *";
        TxtOcrMonto.Text = receipt.Total.HasValue
            ? receipt.Total.Value.ToString("0.00", CultureInfo.InvariantCulture)
            : string.Empty;
        DpOcrFecha.Date = receipt.IssueDate ?? DateTime.Today;

        // Auto-categorizar según palabras clave del comprobante
        SeleccionarCategoriaSugerida(receipt);

        // 2. Configurar badge de confianza global
        double conf = receipt.OverallConfidence > 0 ? receipt.OverallConfidence : ocrResult.Confidence;
        LblConfianzaGlobal.Text = $"{conf:P0} OCR";
        LblSubtituloMotor.Text = $"Motor: {ocrResult.EngineName} · Revisa y guarda en 1 toque";

        if (conf >= 0.75)
        {
            BadgeConfianzaGlobal.BackgroundColor = Color.FromArgb("#E8F8F0");
            BadgeConfianzaGlobal.Stroke = Colors.Transparent;
            BadgeConfianzaGlobal.StrokeThickness = 0;
            LblConfianzaGlobal.TextColor = Color.FromArgb("#1E8E53");
        }
        else if (conf >= 0.50)
        {
            BadgeConfianzaGlobal.BackgroundColor = Color.FromArgb("#FEF3C7");
            BadgeConfianzaGlobal.Stroke = Colors.Transparent;
            BadgeConfianzaGlobal.StrokeThickness = 0;
            LblConfianzaGlobal.TextColor = Color.FromArgb("#B45309");
        }
        else
        {
            BadgeConfianzaGlobal.BackgroundColor = Color.FromArgb("#FEE2E2");
            BadgeConfianzaGlobal.Stroke = Colors.Transparent;
            BadgeConfianzaGlobal.StrokeThickness = 0;
            LblConfianzaGlobal.TextColor = Color.FromArgb("#B91C1C");
        }

        // 3. Construir desglose fiscal detallado
        ReceiptDetailsContainer.Children.Clear();

        AgregarCampo(ReceiptDetailsContainer, "Tipo de comprobante", tipoTexto,
            receipt.GetFieldConfidence(ReceiptFieldNames.DocumentType));

        if (!string.IsNullOrWhiteSpace(receipt.EmitterTaxId))
        {
            AgregarCampo(ReceiptDetailsContainer, "RUC Emisor", receipt.EmitterTaxId,
                receipt.GetFieldConfidence(ReceiptFieldNames.EmitterTaxId),
                receipt.IsFieldDoubtful(ReceiptFieldNames.EmitterTaxId));
        }

        if (!string.IsNullOrWhiteSpace(receipt.EmitterName))
        {
            AgregarCampo(ReceiptDetailsContainer, "Razón Social", receipt.EmitterName,
                receipt.GetFieldConfidence(ReceiptFieldNames.EmitterName),
                receipt.IsFieldDoubtful(ReceiptFieldNames.EmitterName));
        }

        if (!string.IsNullOrWhiteSpace(receipt.SeriesAndNumber))
        {
            AgregarCampo(ReceiptDetailsContainer, "Serie - Correlativo", receipt.SeriesAndNumber,
                receipt.GetFieldConfidence(ReceiptFieldNames.SeriesAndNumber),
                receipt.IsFieldDoubtful(ReceiptFieldNames.SeriesAndNumber));
        }

        if (receipt.IssueDate.HasValue)
        {
            AgregarCampo(ReceiptDetailsContainer, "Fecha detectada", receipt.IssueDate.Value.ToString("dd/MM/yyyy"),
                receipt.GetFieldConfidence(ReceiptFieldNames.IssueDate),
                receipt.IsFieldDoubtful(ReceiptFieldNames.IssueDate));
        }

        AgregarCampo(ReceiptDetailsContainer, "Moneda", $"{receipt.CurrencySymbol} ({receipt.Currency})",
            receipt.GetFieldConfidence(ReceiptFieldNames.Currency));

        if (receipt.Subtotal.HasValue)
        {
            AgregarCampo(ReceiptDetailsContainer, "Op. Gravada / Subtotal", $"{receipt.CurrencySymbol} {receipt.Subtotal.Value:N2}",
                receipt.GetFieldConfidence(ReceiptFieldNames.Subtotal),
                receipt.IsFieldDoubtful(ReceiptFieldNames.Subtotal));
        }

        if (receipt.TaxAmount.HasValue)
        {
            AgregarCampo(ReceiptDetailsContainer, "IGV (18%)", $"{receipt.CurrencySymbol} {receipt.TaxAmount.Value:N2}",
                receipt.GetFieldConfidence(ReceiptFieldNames.TaxAmount),
                receipt.IsFieldDoubtful(ReceiptFieldNames.TaxAmount));
        }

        if (receipt.Total.HasValue)
        {
            AgregarCampo(ReceiptDetailsContainer, "IMPORTE TOTAL", $"{receipt.CurrencySymbol} {receipt.Total.Value:N2}",
                receipt.GetFieldConfidence(ReceiptFieldNames.Total),
                receipt.IsFieldDoubtful(ReceiptFieldNames.Total),
                esTotal: true);
        }

        // Ítems detectados
        if (receipt.Items.Count > 0)
        {
            ReceiptDetailsContainer.Children.Add(new BoxView
            {
                HeightRequest = 1,
                BackgroundColor = Color.FromArgb("#E5EAF0"),
                Margin = new Thickness(0, 4)
            });

            ReceiptDetailsContainer.Children.Add(new Label
            {
                Text = $"Ítems detectados ({receipt.Items.Count}):",
                FontSize = 13,
                FontAttributes = FontAttributes.Bold,
                TextColor = ColorPrimario
            });

            foreach (var item in receipt.Items)
            {
                var itemCard = new Border
                {
                    BackgroundColor = Color.FromArgb("#F5FAFD"),
                    Stroke = Colors.Transparent,
                    StrokeThickness = 0,
                    StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(10) },
                    Padding = new Thickness(12, 8),
                    Margin = new Thickness(0, 1)
                };

                var itemGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitionCollection
                    {
                        new ColumnDefinition { Width = GridLength.Star },
                        new ColumnDefinition { Width = GridLength.Auto }
                    },
                    ColumnSpacing = 8
                };

                var cantStr = item.Quantity != 1m || !string.IsNullOrWhiteSpace(item.Unit)
                    ? $"{item.Quantity}{(string.IsNullOrWhiteSpace(item.Unit) ? "" : " " + item.Unit)} × "
                    : string.Empty;

                var lblDesc = new Label
                {
                    Text = $"{cantStr}{item.Description}",
                    FontSize = 12,
                    TextColor = ColorPrimario,
                    VerticalOptions = LayoutOptions.Center
                };
                Grid.SetColumn(lblDesc, 0);

                var lblPrecio = new Label
                {
                    Text = $"{receipt.CurrencySymbol} {item.TotalPrice:N2}",
                    FontSize = 12,
                    FontAttributes = FontAttributes.Bold,
                    TextColor = Color.FromArgb("#1995C9"),
                    VerticalOptions = LayoutOptions.Center
                };
                Grid.SetColumn(lblPrecio, 1);

                itemGrid.Children.Add(lblDesc);
                itemGrid.Children.Add(lblPrecio);
                itemCard.Content = itemGrid;
                ReceiptDetailsContainer.Children.Add(itemCard);
            }
        }

        // Advertencias de validación
        if (receipt.ValidationWarnings.Count > 0)
        {
            foreach (var warning in receipt.ValidationWarnings)
            {
                ReceiptDetailsContainer.Children.Add(new Label
                {
                    Text = $"⚠ {warning}",
                    FontSize = 11.5,
                    TextColor = ColorAdvertencia,
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }
        }

        MostrarPanel("resultadoOcr");
    }

    private void SeleccionarCategoriaSugerida(ReceiptData receipt)
    {
        if (_categorias.Count == 0)
            return;

        string texto = $"{receipt.EmitterName} {string.Join(" ", receipt.Items.Select(i => i.Description))} {receipt.RawOcrText}".ToUpperInvariant();

        string idSugerido = "cat_servicios";
        if (texto.Contains("RESTAURANT") || texto.Contains("POLLERIA") || texto.Contains("CAFE") ||
            texto.Contains("ALMUERZO") || texto.Contains("MENU") || texto.Contains("MENÚ") ||
            texto.Contains("CHIFA") || texto.Contains("CEVICHERIA") || texto.Contains("PANADERIA") ||
            texto.Contains("FOOD") || texto.Contains("GASEOSA") || texto.Contains("BEBIDA"))
        {
            idSugerido = "cat_alimentacion";
        }
        else if (texto.Contains("GRIFO") || texto.Contains("PETRO") || texto.Contains("PRIMAX") ||
                 texto.Contains("REPSOL") || texto.Contains("GASOLINA") || texto.Contains("DIESEL") ||
                 texto.Contains("PEAJE") || texto.Contains("COMBUSTIBLE") || texto.Contains("COCHERA") ||
                 texto.Contains("ESTACIONAMIENTO"))
        {
            idSugerido = "cat_combustible";
        }
        else if (texto.Contains("HOTEL") || texto.Contains("HOSTAL") || texto.Contains("HOSPEDAJE") ||
                 texto.Contains("ALOJAMIENTO") || texto.Contains("HABITACION"))
        {
            idSugerido = "cat_hospedaje";
        }
        else if (texto.Contains("TAXI") || texto.Contains("PASAJE") || texto.Contains("TRANSPORTE") ||
                 texto.Contains("MOVILIDAD") || texto.Contains("UBER") || texto.Contains("CABIFY") ||
                 texto.Contains("AEROLINEA") || texto.Contains("LATAM") || texto.Contains("BUS"))
        {
            idSugerido = "cat_transporte";
        }
        else if (texto.Contains("FERRETERIA") || texto.Contains("SODIMAC") || texto.Contains("PROMART") ||
                 texto.Contains("MAESTRO") || texto.Contains("LIBRERIA") || texto.Contains("UTILES") ||
                 texto.Contains("REPUESTO") || texto.Contains("MATERIAL"))
        {
            idSugerido = "cat_materiales";
        }

        int idx = _categorias.FindIndex(c => string.Equals(c.Id, idSugerido, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            PkOcrCategoria.SelectedIndex = idx;
        }
        else if (PkOcrCategoria.SelectedIndex < 0)
        {
            PkOcrCategoria.SelectedIndex = 0;
        }
    }

    private static string FormatearTipoDocumento(ReceiptDocumentType docType) => docType switch
    {
        ReceiptDocumentType.Factura => "Factura Electrónica",
        ReceiptDocumentType.Boleta => "Boleta de Venta",
        ReceiptDocumentType.NotaDeCredito => "Nota de Crédito",
        ReceiptDocumentType.Ticket => "Ticket / Recibo",
        _ => "Comprobante de Pago"
    };

    private Gasto ConstruirGastoDesdeOcr()
    {
        var receipt = _ultimoReceipt ?? new ReceiptData();
        string descripcion = TxtOcrDescripcion.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(descripcion))
        {
            descripcion = !string.IsNullOrWhiteSpace(receipt.EmitterName)
                ? receipt.EmitterName
                : "Comprobante escaneado con Scanit";
        }

        decimal monto = receipt.Total ?? 0m;
        if (!string.IsNullOrWhiteSpace(TxtOcrMonto.Text))
        {
            var textoNormalizado = TxtOcrMonto.Text.Trim().Replace(',', '.');
            if (decimal.TryParse(textoNormalizado, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                monto = parsed;
            }
        }

        var categoria = (_categorias.Count > 0 && PkOcrCategoria.SelectedIndex >= 0 && PkOcrCategoria.SelectedIndex < _categorias.Count)
            ? _categorias[PkOcrCategoria.SelectedIndex]
            : new CategoriaGasto { Id = "cat_servicios", Nombre = "Servicios y Otros" };

        string itemsResumen = receipt.Items.Count > 0
            ? string.Join("; ", receipt.Items.Select(i => $"{i.Description} ({receipt.CurrencySymbol} {i.TotalPrice:N2})"))
            : string.Empty;

        var comprobante = new Comprobante
        {
            Id = Guid.NewGuid().ToString("N"),
            TipoComprobante = FormatearTipoDocumento(receipt.DocumentType),
            SerieNumero = receipt.SeriesAndNumber ?? string.Empty,
            RucEmisor = receipt.EmitterTaxId ?? string.Empty,
            RazonSocialEmisor = receipt.EmitterName ?? descripcion,
            FechaEmision = DpOcrFecha.Date ?? receipt.IssueDate ?? DateTime.Today,
            Moneda = receipt.Currency,
            SimboloMoneda = receipt.CurrencySymbol,
            Subtotal = receipt.Subtotal ?? Math.Round(monto / 1.18m, 2),
            Igv = receipt.TaxAmount ?? Math.Round(monto - Math.Round(monto / 1.18m, 2), 2),
            Total = monto,
            ConfianzaOcr = receipt.OverallConfidence,
            ImagenRuta = _scanResult?.ProcessedImagePath ?? receipt.ImagePath,
            ItemsResumen = itemsResumen
        };

        return new Gasto
        {
            Descripcion = descripcion,
            Monto = monto,
            Moneda = receipt.Currency,
            SimboloMoneda = receipt.CurrencySymbol,
            Fecha = DpOcrFecha.Date ?? receipt.IssueDate ?? DateTime.Now,
            CategoriaGastoId = categoria.Id,
            Categoria = categoria,
            ComprobanteId = comprobante.Id,
            Comprobante = comprobante,
            Estado = "Pendiente",
            OrigenScanit = true
        };
    }

    private async void OnGuardarGastoDirectoClicked(object? sender, EventArgs e)
    {
        if (_procesando)
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarSiPerteneceASesionExpirada(generacion, uid);
            return;
        }

        var gasto = ConstruirGastoDesdeOcr();
        if (gasto.Monto <= 0)
        {
            await DisplayAlertAsync("Monto requerido", "Por favor ingresa o verifica el importe total del comprobante antes de guardar.", "Aceptar");
            TxtOcrMonto.Focus();
            return;
        }

        _procesando = true;
        BtnGuardarGastoDirecto.Text = "Guardando en RendiGastos...";

        try
        {
            bool guardado = _gastoServicio is GastoServicio gastoServicioConcreto
                ? await gastoServicioConcreto.GuardarGastoSiSesionVigenteAsync(gasto, generacion, uid)
                : await _gastoServicio.GuardarGastoAsync(gasto);

            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
                return;
            }

            if (guardado)
            {
                bool irAGastos = await DisplayAlertAsync(
                    "¡Comprobante Registrado! ⚡",
                    $"Se guardó \"{gasto.Descripcion}\" por {gasto.SimboloMoneda} {gasto.Monto:N2} en tus gastos.",
                    "Ver Mis Gastos",
                    "Escanear otro");

                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarSiPerteneceASesionExpirada(generacion, uid);
                    return;
                }

                LimpiarEstadoActual();

                if (irAGastos && EsSesionVigente(generacion, uid) && Shell.Current is not null)
                {
                    await Shell.Current.GoToAsync(Rutas.RutaGastos, animate: false);
                }
            }
            else
            {
                await DisplayAlertAsync(
                    "No se pudo guardar",
                    _gastoServicio.UltimoError ?? "Verifica tu sesión e inténtalo nuevamente.",
                    "Aceptar");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SCANIT] Error guardando gasto directo: {ex.Message}");
            if (EsSesionVigente(generacion, uid))
            {
                await DisplayAlertAsync("Error", "Ocurrió un problema al guardar el gasto.", "Aceptar");
            }
            else
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
            }
        }
        finally
        {
            _procesando = false;
            BtnGuardarGastoDirecto.Text = "💾  Guardar Gasto Ahora ⚡";
        }
    }

    private async void OnEnviarACrearGastoClicked(object? sender, EventArgs e)
    {
        if (_procesando)
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarSiPerteneceASesionExpirada(generacion, uid);
            return;
        }

        _procesando = true;
        try
        {
            var borrador = ConstruirGastoDesdeOcr();
            if (_gastoServicio is GastoServicio gastoServicioConcreto)
            {
                if (!gastoServicioConcreto.TryEstablecerBorradorScanit(borrador, generacion, uid))
                {
                    LimpiarSiPerteneceASesionExpirada(generacion, uid);
                    return;
                }
            }
            else
            {
                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarSiPerteneceASesionExpirada(generacion, uid);
                    return;
                }

                _gastoServicio.BorradorScanit = borrador;
            }

            if (EsSesionVigente(generacion, uid) && Shell.Current is not null)
            {
                await Shell.Current.GoToAsync(Rutas.CrearGasto, animate: false);
            }
        }
        finally
        {
            _procesando = false;
        }
    }

    private void AgregarCampo(VerticalStackLayout container, string etiqueta, string valor, double confianza, bool dudoso = false, bool esTotal = false)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection
            {
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = GridLength.Star },
                new ColumnDefinition { Width = GridLength.Auto }
            },
            Margin = new Thickness(0, 2, 0, 2)
        };

        var lblEtiqueta = new Label
        {
            Text = $"{etiqueta}:",
            FontSize = esTotal ? 14 : 12.5,
            FontAttributes = esTotal ? FontAttributes.Bold : FontAttributes.None,
            TextColor = ColorSecundario,
            VerticalOptions = LayoutOptions.Center
        };
        Grid.SetColumn(lblEtiqueta, 0);
        grid.Children.Add(lblEtiqueta);

        var lblValor = new Label
        {
            Text = valor,
            FontSize = esTotal ? 15.5 : 13,
            FontAttributes = FontAttributes.Bold,
            TextColor = dudoso ? ColorError : (esTotal ? Color.FromArgb("#1995C9") : ColorPrimario),
            HorizontalOptions = LayoutOptions.End,
            HorizontalTextAlignment = TextAlignment.End,
            VerticalOptions = LayoutOptions.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        Grid.SetColumn(lblValor, 1);
        grid.Children.Add(lblValor);

        if (confianza > 0)
        {
            var confColor = confianza >= 0.75 ? ColorExito : (confianza >= 0.5 ? ColorAdvertencia : ColorError);
            var lblConfianza = new Label
            {
                Text = $"{confianza:P0}",
                FontSize = 10.5,
                FontAttributes = FontAttributes.Bold,
                TextColor = confColor,
                HorizontalOptions = LayoutOptions.End,
                VerticalOptions = LayoutOptions.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(lblConfianza, 2);
            grid.Children.Add(lblConfianza);
        }

        container.Children.Add(grid);
    }

    private void OnProcesarOtraClicked(object? sender, EventArgs e)
    {
        if (_procesando)
            return;

        if (_scanResult is null)
        {
            MostrarPanel("inicial");
            return;
        }

        MostrarPanel("vistaPrevia");
    }

    private void OnCancelarClicked(object? sender, EventArgs e)
    {
        if (_procesando)
            return;

        LimpiarEstadoActual();
    }

    private void LimpiarEstadoActual()
    {
        _scanResult = null;
        _ultimoReceipt = null;
        ImgVistaPrevia.Source = null;
        LblInfoImagen.Text = string.Empty;
        TxtOcrDescripcion.Text = string.Empty;
        TxtOcrMonto.Text = string.Empty;
        LblTituloMontoOcr.Text = "Importe Total (S/) *";
        DpOcrFecha.Date = DateTime.Today;
        LblConfianzaGlobal.Text = string.Empty;
        LblSubtituloMotor.Text = string.Empty;
        ReceiptDetailsContainer.Children.Clear();
        LblError.Text = string.Empty;
        if (_categorias.Count > 0 && PkOcrCategoria.ItemsSource is not null)
        {
            PkOcrCategoria.SelectedIndex = 0;
        }
        MostrarPanel("inicial");
    }

    private void OnReintentarClicked(object? sender, EventArgs e)
    {
        if (_procesando)
            return;

        if (_scanResult is not null)
        {
            MostrarPanel("vistaPrevia");
        }
        else
        {
            MostrarPanel("inicial");
        }
    }

    private void MostrarError(string mensaje)
    {
        LblError.Text = mensaje;
        MostrarPanel("error");
    }
}
