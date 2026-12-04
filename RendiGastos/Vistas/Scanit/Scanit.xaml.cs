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
using RendiGastos.Vistas.Gastos;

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
    private long _operacionGuardadoId;
    private long _receiptGeneracionSesion;
    private string? _receiptUidSesion;
    private string? _montoTextoInicialOcr;
    private CancellationTokenSource? _operacionCts;
    private readonly object _ctsSync = new();
    private enum OrigenMonedaScanit
    {
        Desconocida = 0,
        ReconocidaOcr = 1,
        SeleccionadaManualmente = 2
    }

    private List<CategoriaGasto> _categorias = new();
    private string _monedaPreferida = "PEN";
    private OrigenMonedaScanit _origenMonedaReceipt = OrigenMonedaScanit.Desconocida;
    private string? _monedaConfirmadaUsuario;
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

    private static bool EsUidAutenticadoValido(string? uid)
    {
        return !string.IsNullOrWhiteSpace(uid) &&
               !string.Equals(uid, "usuario_local", StringComparison.OrdinalIgnoreCase);
    }

    private void OnSesionCambiada()
    {
        Interlocked.Increment(ref _operacionGuardadoId);
        CancelarOperacionActiva();
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var (generacion, uid) = ObtenerInstantaneaSesion();
            if (generacion != _generacionSesionActual ||
                !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
                !EsUidAutenticadoValido(uid))
            {
                _generacionSesionActual = generacion;
                _uidSesionActual = EsUidAutenticadoValido(uid) ? uid : null;
                _procesando = false;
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
        {
            var (generacion, uid) = authConcreto.ObtenerInstantaneaSesion();
            return (generacion, EsUidAutenticadoValido(uid) ? uid : null);
        }

        var uidActual = auth?.ObtenerUidActual();
        return (0, EsUidAutenticadoValido(uidActual) ? uidActual : null);
    }

    private bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (!EsUidAutenticadoValido(uidEsperado))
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

            // Recuperación automática en un solo escaneo (máximo 1 intento adicional sobre la imagen original ya capturada)
            // únicamente cuando falte subtotal/IGV/total o exista incoherencia financiera en el resultado inicial.
            var originalRuta = _scanResult.OriginalFilePath;
            if (RequiereRecuperacionUnicaOcr(receiptData) &&
                !string.IsNullOrWhiteSpace(originalRuta) &&
                !string.Equals(originalRuta, imagenRuta, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(originalRuta))
            {
                var ocrOriginal = await _ocrService.RecognizeFromFileAsync(
                    originalRuta,
                    preprocess: false,
                    cancellationToken: cts.Token);

                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarSiPerteneceASesionExpirada(generacion, uid);
                    return;
                }

                if (ocrOriginal.IsSuccess)
                {
                    var receiptOriginal = await _receiptParser.ParseAsync(ocrOriginal, countryCode: "PE", cancellationToken: cts.Token);
                    if (!EsSesionVigente(generacion, uid))
                    {
                        LimpiarSiPerteneceASesionExpirada(generacion, uid);
                        return;
                    }

                    if (EsMejorResultadoMismoDocumento(receiptOriginal, receiptData))
                    {
                        ocrResult = ocrOriginal;
                        receiptData = receiptOriginal;
                    }
                }
            }

            receiptData.ImagePath = imagenRuta;

            // D2 / REG-OCR-05: No atribuir al OCR una moneda seleccionada como preferencia previa ni sobrescribir contradicciones.
            // Conservar estrictamente el estado real reconocido por OCR (PEN/USD) o Desconocida para resolución explícita.
            _monedaConfirmadaUsuario = null;
            _origenMonedaReceipt = TryResolverMonedaOcr(receiptData, out _, out _) &&
                                   !receiptData.IsFieldDoubtful(ReceiptFieldNames.Currency)
                ? OrigenMonedaScanit.ReconocidaOcr
                : OrigenMonedaScanit.Desconocida;

            _ultimoReceipt = receiptData;
            _receiptGeneracionSesion = generacion;
            _receiptUidSesion = uid;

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

    private static bool RequiereRecuperacionUnicaOcr(ReceiptData receipt)
    {
        if (receipt is null)
            return true;

        bool esRxH = receipt.DocumentType == ReceiptDocumentType.ReciboPorHonorarios;

        if (!receipt.Total.HasValue || receipt.Total.Value <= 0m)
            return true;

        if (!receipt.Subtotal.HasValue)
            return true;

        if (!esRxH && !receipt.TaxAmount.HasValue)
            return true;

        if (TieneIncoherenciaFinanciera(receipt))
            return true;

        if (receipt.Items.Count == 0)
            return true;

        return false;
    }

    private static bool TieneIncoherenciaFinanciera(ReceiptData receipt)
    {
        if (receipt.Subtotal.HasValue && receipt.Total.HasValue && receipt.Subtotal.Value > receipt.Total.Value)
            return true;

        if (receipt.TaxAmount is > 0m && receipt.Total.HasValue && receipt.TaxAmount.Value >= receipt.Total.Value)
            return true;

        if (receipt.Subtotal.HasValue && receipt.TaxAmount.HasValue && receipt.Total.HasValue &&
            Math.Abs((receipt.Subtotal.Value + receipt.TaxAmount.Value) - receipt.Total.Value) > 0.01m)
        {
            return true;
        }

        foreach (var w in receipt.ValidationWarnings)
        {
            if (w.Contains("no coincide con el Total", StringComparison.OrdinalIgnoreCase) ||
                w.Contains("supera el Total", StringComparison.OrdinalIgnoreCase) ||
                w.Contains("igual o superior al Total", StringComparison.OrdinalIgnoreCase) ||
                w.Contains("múltiples candidatos incompatibles", StringComparison.OrdinalIgnoreCase) ||
                w.Contains("Bloque vertical de resumen tributario ambiguo", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TieneConflictoQrOcr(ReceiptData receipt)
    {
        foreach (var w in receipt.ValidationWarnings)
        {
            if (w.Contains("QR", StringComparison.OrdinalIgnoreCase) &&
                (w.Contains("Conflicto", StringComparison.OrdinalIgnoreCase) ||
                 w.Contains("difiere", StringComparison.OrdinalIgnoreCase) ||
                 w.Contains("discrepancia", StringComparison.OrdinalIgnoreCase) ||
                 w.Contains("no se combinaron", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool EsMejorResultadoMismoDocumento(ReceiptData candidato, ReceiptData actual)
    {
        // Nunca reemplazar un resultado que detectó conflicto QR/OCR por uno que oculte dicho conflicto.
        if (TieneConflictoQrOcr(actual) && !TieneConflictoQrOcr(candidato))
            return false;

        // Nunca adoptar un candidato que introduzca conflicto QR/OCR o incoherencia financiera nueva.
        bool actualIncoherente = TieneIncoherenciaFinanciera(actual);
        bool candidatoIncoherente = TieneIncoherenciaFinanciera(candidato);

        if (candidatoIncoherente && !actualIncoherente)
            return false;

        if (actualIncoherente && !candidatoIncoherente && candidato.Total is > 0m)
            return true;

        // No descartar una lista de productos válida únicamente porque otra variante difiere levemente en impuestos,
        // salvo que el resultado actual tenga incoherencia financiera grave.
        bool actualTieneItems = actual.Items.Any(it => !string.IsNullOrWhiteSpace(it.Description));
        bool candidatoTieneItems = candidato.Items.Any(it => !string.IsNullOrWhiteSpace(it.Description));
        if (actualTieneItems && !candidatoTieneItems && !actualIncoherente)
            return false;

        int scoreActual = CalcularPuntajeEvidenciaFinanciera(actual);
        int scoreCandidato = CalcularPuntajeEvidenciaFinanciera(candidato);
        return scoreCandidato > scoreActual;
    }

    private static int CalcularPuntajeEvidenciaFinanciera(ReceiptData r)
    {
        int score = 0;
        bool esRxH = r.DocumentType == ReceiptDocumentType.ReciboPorHonorarios;

        if (!string.IsNullOrWhiteSpace(r.EmitterTaxId))
            score += 5;

        if (!string.IsNullOrWhiteSpace(r.SeriesAndNumber))
            score += 5;

        if (r.Total is > 0m)
        {
            score += r.GetFieldConfidence(ReceiptFieldNames.Total) >= 0.75 ? 30 : 12;
        }

        if (r.Subtotal.HasValue)
        {
            score += r.GetFieldConfidence(ReceiptFieldNames.Subtotal) >= 0.75 ? 25 : 8;
        }

        if (!esRxH && r.TaxAmount.HasValue)
        {
            score += r.GetFieldConfidence(ReceiptFieldNames.TaxAmount) >= 0.75 ? 25 : 8;
        }

        if (!string.IsNullOrWhiteSpace(r.Currency) && r.GetFieldConfidence(ReceiptFieldNames.Currency) >= 0.75)
        {
            score += 10;
        }

        // Evaluar calidad e integridad de ítems (descripciones válidas e importes individuales coherentes con el Total)
        int itemsValidos = r.Items.Count(it => !string.IsNullOrWhiteSpace(it.Description) && it.Description.Trim().Length >= 3);
        if (itemsValidos > 0)
        {
            score += Math.Min(20, itemsValidos * 5);
            int itemsConPrecio = r.Items.Count(it => it.TotalPrice > 0m);
            score += Math.Min(16, itemsConPrecio * 4);

            if (r.Total is > 0m)
            {
                decimal sumaItems = r.Items.Sum(it => it.TotalPrice);
                if (sumaItems > 0m && sumaItems <= r.Total.Value + 0.05m)
                {
                    score += Math.Abs(sumaItems - r.Total.Value) <= 0.10m ? 15 : 5;
                }
            }
        }

        // Bonificación por coherencia matemática verificada sin contradicciones ni advertencias financieras graves
        if (r.Subtotal.HasValue && r.TaxAmount.HasValue && r.Total is > 0m &&
            Math.Abs((r.Subtotal.Value + r.TaxAmount.Value) - r.Total.Value) <= 0.01m &&
            !TieneIncoherenciaFinanciera(r))
        {
            score += 30;
        }

        if (TieneIncoherenciaFinanciera(r))
        {
            score -= 50;
        }

        return score;
    }

    private void MostrarResultadoComprobante(ReceiptData receipt, OcrResult ocrResult)
    {
        // 1. Poblar formulario editable rápido
        string tipoTexto = ResolverTipoComprobanteParaGasto(receipt);
        string emisor = !string.IsNullOrWhiteSpace(receipt.EmitterName)
            ? receipt.EmitterName
            : (receipt.Items.FirstOrDefault()?.Description ?? "Consumo comercial");

        string serieTexto = !string.IsNullOrWhiteSpace(receipt.SeriesAndNumber)
            ? $" ({receipt.SeriesAndNumber})"
            : string.Empty;

        bool monedaEfectivaOk = TryResolverMonedaEfectiva(receipt, out string codigoMonedaPreview, out string simboloMonedaPreview, out bool monedaManualPreview);

        TxtOcrDescripcion.Text = $"{emisor}{serieTexto}";
        LblTituloMontoOcr.Text = monedaEfectivaOk
            ? $"Importe Total ({simboloMonedaPreview}) *"
            : "Importe Total (Moneda por confirmar) *";
        if (receipt.Total.HasValue && receipt.Total.Value > 0m)
        {
            TxtOcrMonto.Text = PoliticaFinancieraGastos.TryValidarImporteTotalDecimal(receipt.Total.Value, out _)
                ? receipt.Total.Value.ToString("0.00", CultureInfo.InvariantCulture)
                : receipt.Total.Value.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            TxtOcrMonto.Text = string.Empty;
        }
        _montoTextoInicialOcr = TxtOcrMonto.Text;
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
            receipt.GetFieldConfidence(ReceiptFieldNames.DocumentType),
            receipt.IsFieldDoubtful(ReceiptFieldNames.DocumentType));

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

        if (monedaManualPreview && monedaEfectivaOk)
        {
            // No atribuir confianza OCR a una moneda seleccionada manualmente por el usuario (D2).
            AgregarCampo(ReceiptDetailsContainer, "Moneda", $"{simboloMonedaPreview} ({codigoMonedaPreview}) · Seleccionada manualmente",
                0,
                dudoso: false);
        }
        else if (monedaEfectivaOk)
        {
            AgregarCampo(ReceiptDetailsContainer, "Moneda", $"{simboloMonedaPreview} ({codigoMonedaPreview})",
                receipt.GetFieldConfidence(ReceiptFieldNames.Currency),
                receipt.IsFieldDoubtful(ReceiptFieldNames.Currency));
        }
        else
        {
            AgregarCampo(ReceiptDetailsContainer, "Moneda", "No reconocida (seleccionar PEN o USD)",
                0,
                dudoso: true);
        }

        string simboloParaDesglose = monedaEfectivaOk ? simboloMonedaPreview : string.Empty;
        var vistaPreviaTributaria = PoliticaFinancieraGastos.ResolverPresentacionVistaPreviaTributaria(receipt, simboloParaDesglose);

        AgregarCampo(ReceiptDetailsContainer, "Op. Gravada / Subtotal",
            vistaPreviaTributaria.TextoSubtotal,
            vistaPreviaTributaria.ConfianzaSubtotal,
            vistaPreviaTributaria.SubtotalDudoso);

        AgregarCampo(ReceiptDetailsContainer, "IGV",
            vistaPreviaTributaria.TextoIgv,
            vistaPreviaTributaria.ConfianzaIgv,
            vistaPreviaTributaria.IgvDudoso);

        if (receipt.Total.HasValue)
        {
            bool totalValido = PoliticaFinancieraGastos.TryValidarImporteTotalDecimal(receipt.Total.Value, out _);
            string prefijoTotal = string.IsNullOrWhiteSpace(simboloParaDesglose) ? string.Empty : $"{simboloParaDesglose} ";
            AgregarCampo(ReceiptDetailsContainer, "IMPORTE TOTAL", $"{prefijoTotal}{receipt.Total.Value:N2}",
                receipt.GetFieldConfidence(ReceiptFieldNames.Total),
                !totalValido || receipt.IsFieldDoubtful(ReceiptFieldNames.Total),
                esTotal: true);
        }
        else
        {
            AgregarCampo(ReceiptDetailsContainer, "IMPORTE TOTAL", "No reconocido", 0, dudoso: true, esTotal: true);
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

    private static string FormatearTipoDocumento(ReceiptDocumentType docType) =>
        PoliticaFinancieraGastos.FormatearTipoDocumento(docType);

    private static string ResolverTipoComprobanteParaGasto(ReceiptData receipt) =>
        PoliticaFinancieraGastos.ResolverTipoComprobanteParaGasto(receipt);

    private static bool TryResolverMonedaOcr(ReceiptData receipt, out string codigoMoneda, out string simboloMoneda)
    {
        if (!string.IsNullOrWhiteSpace(receipt.Currency))
        {
            return PoliticaFinancieraGastos.TryNormalizarMonedaSoportada(receipt.Currency, out codigoMoneda, out simboloMoneda);
        }

        return PoliticaFinancieraGastos.TryNormalizarMonedaSoportada(receipt.CurrencySymbol, out codigoMoneda, out simboloMoneda);
    }

    private bool TryResolverMonedaEfectiva(
        ReceiptData receipt,
        out string codigoMoneda,
        out string simboloMoneda,
        out bool seleccionadaManualmente)
    {
        if (_origenMonedaReceipt == OrigenMonedaScanit.SeleccionadaManualmente &&
            !string.IsNullOrWhiteSpace(_monedaConfirmadaUsuario) &&
            PoliticaFinancieraGastos.TryNormalizarMonedaSoportada(_monedaConfirmadaUsuario, out codigoMoneda, out simboloMoneda))
        {
            seleccionadaManualmente = true;
            return true;
        }

        seleccionadaManualmente = false;
        return TryResolverMonedaOcr(receipt, out codigoMoneda, out simboloMoneda);
    }

    private bool TryResolverImporteDesdeOcr(
        ReceiptData receipt,
        string? monedaEsperada,
        out decimal monto,
        out string mensajeError)
    {
        monto = 0m;
        mensajeError = string.Empty;

        string textoActual = TxtOcrMonto.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(textoActual))
        {
            mensajeError = "El importe total no fue reconocido o está vacío. Ingresa un importe válido o revísalo en el formulario.";
            return false;
        }

        // Si el usuario no editó el campo y ReceiptData ya entregó un decimal, validarlo directamente sin reconvertirlo.
        if (_montoTextoInicialOcr is not null &&
            string.Equals(textoActual, _montoTextoInicialOcr.Trim(), StringComparison.Ordinal) &&
            receipt.Total.HasValue)
        {
            if (PoliticaFinancieraGastos.TryValidarImporteTotalDecimal(receipt.Total.Value, out mensajeError))
            {
                monto = receipt.Total.Value;
                return true;
            }

            return false;
        }

        return PoliticaFinancieraGastos.TryParsearImporteOcr(textoActual, monedaEsperada, out monto, out mensajeError);
    }

    private Gasto ConstruirGastoDesdeOcr(
        ReceiptData receipt,
        decimal monto,
        string moneda,
        string simboloMoneda,
        decimal subtotal,
        decimal igv)
    {
        string descripcion = TxtOcrDescripcion.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(descripcion))
        {
            descripcion = !string.IsNullOrWhiteSpace(receipt.EmitterName)
                ? receipt.EmitterName
                : "Comprobante escaneado con Scanit";
        }

        var categoria = (_categorias.Count > 0 && PkOcrCategoria.SelectedIndex >= 0 && PkOcrCategoria.SelectedIndex < _categorias.Count)
            ? _categorias[PkOcrCategoria.SelectedIndex]
            : new CategoriaGasto { Id = "cat_servicios", Nombre = "Servicios y Otros" };

        string itemsResumen = receipt.Items.Count > 0
            ? string.Join("; ", receipt.Items.Select(i => $"{i.Description} ({simboloMoneda} {i.TotalPrice:N2})"))
            : string.Empty;

        // Regla EXT-SCAN-01: conservar exclusivamente los valores financieros validados,
        // sin inventar jamás subtotal ni IGV a partir de una tasa asumida del 18%.
        var comprobante = new Comprobante
        {
            Id = Guid.NewGuid().ToString("N"),
            TipoComprobante = ResolverTipoComprobanteParaGasto(receipt),
            SerieNumero = receipt.SeriesAndNumber ?? string.Empty,
            RucEmisor = receipt.EmitterTaxId ?? string.Empty,
            RazonSocialEmisor = receipt.EmitterName ?? descripcion,
            FechaEmision = DpOcrFecha.Date ?? receipt.IssueDate ?? DateTime.Today,
            Moneda = moneda,
            SimboloMoneda = simboloMoneda,
            Subtotal = subtotal,
            Igv = igv,
            Total = monto,
            ConfianzaOcr = receipt.OverallConfidence,
            ImagenRuta = _scanResult?.ProcessedImagePath ?? receipt.ImagePath,
            ItemsResumen = itemsResumen
        };

        return new Gasto
        {
            Descripcion = descripcion,
            Monto = monto,
            Moneda = moneda,
            SimboloMoneda = simboloMoneda,
            Fecha = DpOcrFecha.Date ?? receipt.IssueDate ?? DateTime.Now,
            CategoriaGastoId = categoria.Id,
            Categoria = categoria,
            ComprobanteId = comprobante.Id,
            Comprobante = comprobante,
            Estado = "Pendiente",
            OrigenScanit = true
        };
    }

    private bool EsReceiptDeSesionVigente(long generacion, string? uid, long operacionId)
    {
        return operacionId == Volatile.Read(ref _operacionGuardadoId) &&
               EsSesionVigente(generacion, uid) &&
               (_ultimoReceipt is null ||
                (_receiptGeneracionSesion == generacion &&
                 string.Equals(_receiptUidSesion, uid, StringComparison.Ordinal)));
    }

    private async Task TransferirBorradorACrearGastoAsync(
        ReceiptData receipt,
        long generacion,
        string uid,
        long operacionId,
        decimal montoBorrador,
        string monedaBorrador,
        string simboloBorrador,
        decimal subtotalBorrador,
        decimal igvBorrador,
        string? monedaManualOperacion = null)
    {
        if (!EsReceiptDeSesionVigente(generacion, uid, operacionId) || !EsUidAutenticadoValido(uid))
        {
            LimpiarSiPerteneceASesionExpirada(generacion, uid);
            return;
        }

        // D2 / PRE-B09: validar disponibilidad de Shell antes de establecer cualquier borrador en GastoServicio.
        var shellActual = Shell.Current;
        if (shellActual is null)
        {
            return;
        }

        var borrador = ConstruirGastoDesdeOcr(
            receipt,
            montoBorrador,
            monedaBorrador,
            simboloBorrador,
            subtotalBorrador,
            igvBorrador);

        string comprobanteId = borrador.Comprobante?.Id ?? string.Empty;
        if (string.IsNullOrWhiteSpace(comprobanteId))
        {
            return;
        }

        string? monedaOcrReconocida = TryResolverMonedaOcr(receipt, out var codOcr, out _) &&
                                      !receipt.IsFieldDoubtful(ReceiptFieldNames.Currency)
            ? codOcr
            : null;

        string? monedaManual = !string.IsNullOrWhiteSpace(monedaManualOperacion)
            ? monedaManualOperacion
            : (_origenMonedaReceipt == OrigenMonedaScanit.SeleccionadaManualmente
                ? _monedaConfirmadaUsuario
                : null);

        var contextoRevision = new ContextoRevisionOcrScanit(
            GeneracionSesion: generacion,
            Uid: uid,
            ComprobanteId: comprobanteId,
            Advertencias: receipt.ValidationWarnings.ToList(),
            CamposDudosos: receipt.DoubtfulFields.ToList(),
            RawOcrText: receipt.RawOcrText ?? string.Empty,
            MonedaReconocidaPorOcr: monedaOcrReconocida,
            MonedaSeleccionadaManualmente: monedaManual,
            MontoOriginalOcr: receipt.Total,
            TipoDocumentoOcr: ResolverTipoComprobanteParaGasto(receipt),
            TipoDocumentoReconocido: receipt.DocumentType != ReceiptDocumentType.Unknown,
            IgvExplicitoCero: receipt.TaxAmount.HasValue && receipt.TaxAmount.Value == 0m,
            SubtotalExplicitoCero: receipt.Subtotal.HasValue && receipt.Subtotal.Value == 0m,
            OperacionOrigenId: operacionId);

        if (!ControlBorradorScanit.IntentarEstablecerBorradorSeguro(
                _gastoServicio,
                borrador,
                generacion,
                uid,
                () => EsReceiptDeSesionVigente(generacion, uid, operacionId) && Shell.Current is not null))
        {
            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarSiPerteneceASesionExpirada(generacion, uid);
            }
            return;
        }

        var parametrosNavegacion = new Dictionary<string, object>
        {
            [ContextoRevisionOcrScanit.ClaveNavegacion] = contextoRevision
        };

        try
        {
            if (!EsReceiptDeSesionVigente(generacion, uid, operacionId) || Shell.Current is null)
            {
                ControlBorradorScanit.IntentarLimpiarBorradorSiPerteneceAOperacion(
                    _gastoServicio,
                    borrador,
                    generacion,
                    uid,
                    () => operacionId == Volatile.Read(ref _operacionGuardadoId),
                    () => EsSesionVigente(generacion, uid));
                return;
            }

            await Shell.Current.GoToAsync(Rutas.CrearGasto, animate: false, parametrosNavegacion);

            // PRE-B11: Si la navegación fue cancelada (p. ej. OnNavigating) y no aterrizó en CrearGasto,
            // limpiar condicionalmente solo este borrador si sigue perteneciendo a esta operación y sesión.
            if (Shell.Current?.CurrentPage is not CrearGasto)
            {
                ControlBorradorScanit.IntentarLimpiarBorradorSiPerteneceAOperacion(
                    _gastoServicio,
                    borrador,
                    generacion,
                    uid,
                    () => operacionId == Volatile.Read(ref _operacionGuardadoId),
                    () => EsSesionVigente(generacion, uid));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SCANIT] Error navegando a CrearGasto: {ex.Message}");
            // PRE-B10: Ante excepción de GoToAsync, limpiar condicionalmente solo el borrador creado por esta operación.
            ControlBorradorScanit.IntentarLimpiarBorradorSiPerteneceAOperacion(
                _gastoServicio,
                borrador,
                generacion,
                uid,
                () => operacionId == Volatile.Read(ref _operacionGuardadoId),
                () => EsSesionVigente(generacion, uid));
        }
    }

    private InstantaneaOperacionScanit CapturarInstantaneaOperacion(
        long operacionId,
        long generacion,
        string uid,
        ReceiptData receipt,
        string monedaConfirmada,
        bool monedaConfirmadaManualmente)
    {
        return new InstantaneaOperacionScanit(
            OperacionId: operacionId,
            GeneracionSesion: generacion,
            Uid: uid,
            ReceiptRef: receipt,
            TextoMonto: TxtOcrMonto.Text?.Trim() ?? string.Empty,
            Descripcion: TxtOcrDescripcion.Text?.Trim() ?? string.Empty,
            Fecha: (DpOcrFecha.Date ?? receipt.IssueDate ?? DateTime.Today).Date,
            MonedaConfirmada: monedaConfirmada,
            MonedaConfirmadaManualmente: monedaConfirmadaManualmente,
            RucEmisor: receipt.EmitterTaxId ?? string.Empty,
            SerieNumero: receipt.SeriesAndNumber ?? string.Empty,
            TipoDocumento: receipt.DocumentType);
    }

    private bool EsReceiptActualYOperacionVigente(long generacion, string? uid, long operacionId, ReceiptData receiptEsperado)
    {
        return EsReceiptDeSesionVigente(generacion, uid, operacionId) &&
               (_ultimoReceipt is null || ReferenceEquals(_ultimoReceipt, receiptEsperado));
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

        if (_ultimoReceipt is not null &&
            (_receiptGeneracionSesion != generacion ||
             !string.Equals(_receiptUidSesion, uid, StringComparison.Ordinal)))
        {
            LimpiarSiPerteneceASesionExpirada(generacion, uid);
            return;
        }

        var receipt = _ultimoReceipt ?? new ReceiptData();
        long operacionId = Interlocked.Increment(ref _operacionGuardadoId);
        _procesando = true;

        try
        {
            var conflictosOcrQr = PoliticaFinancieraGastos.EvaluarConflictosOcrQr(
                receipt.ValidationWarnings,
                receipt.DoubtfulFields);

            // D3 / DEF-PREVAL-02 / REG-OCR-05:
            // Evaluar moneda exclusivamente desde el comprobante OCR y mantener cualquier confirmación manual
            // estrictamente acotada a esta operación (nunca persistirla en campos de página antes de guardar).
            var evalMonedaInicial = PoliticaOperacionScanit.EvaluarMonedaInicialOperacion(receipt, conflictosOcrQr);
            string monedaNormalizada = evalMonedaInicial.MonedaOcr;
            string simboloNormalizado = evalMonedaInicial.SimboloOcr;
            bool monedaSeleccionadaManualmente = false;
            ConfirmacionMonedaOperacionScanit? confirmacionMonedaLocal = null;

            if (evalMonedaInicial.RequiereSeleccionUsuario)
            {
                string tituloMoneda = conflictosOcrQr.TieneConflictoMoneda
                    ? "Moneda contradictoria (OCR vs QR): elige la moneda real"
                    : "Moneda no reconocida por OCR: elige PEN o USD";

                string? opcionMoneda = await DisplayActionSheetAsync(
                    tituloMoneda,
                    "Cancelar",
                    null,
                    "PEN — Soles (S/)",
                    "USD — Dólares ($)",
                    "Revisar en formulario");

                if (!EsReceiptActualYOperacionVigente(generacion, uid, operacionId, receipt))
                {
                    if (!EsSesionVigente(generacion, uid))
                    {
                        LimpiarSiPerteneceASesionExpirada(generacion, uid);
                    }
                    return;
                }

                if (!PoliticaOperacionScanit.TryProcesarSeleccionMonedaOperacion(
                        opcionMoneda,
                        operacionId,
                        generacion,
                        uid!,
                        receipt,
                        out confirmacionMonedaLocal,
                        out bool irAFormularioDesdeMoneda))
                {
                    // Cancelación limpia: no se guarda ni se persiste ninguna confirmación.
                    return;
                }

                if (irAFormularioDesdeMoneda)
                {
                    bool montoOk = TryResolverImporteDesdeOcr(receipt, null, out decimal montoTransfer, out _);
                    await TransferirBorradorACrearGastoAsync(
                        receipt,
                        generacion,
                        uid!,
                        operacionId,
                        montoOk ? montoTransfer : 0m,
                        string.Empty,
                        string.Empty,
                        receipt.Subtotal ?? 0m,
                        receipt.TaxAmount ?? 0m,
                        monedaManualOperacion: null);
                    return;
                }

                monedaNormalizada = confirmacionMonedaLocal!.Value.Moneda;
                simboloNormalizado = confirmacionMonedaLocal.Value.Simbolo;
                monedaSeleccionadaManualmente = confirmacionMonedaLocal.Value.EsManual;
            }

            // Capturar instantánea de la operación ya con la moneda determinada para detectar cualquier mutación posterior.
            var instantaneaOperacion = CapturarInstantaneaOperacion(
                operacionId,
                generacion,
                uid!,
                receipt,
                monedaNormalizada,
                monedaSeleccionadaManualmente);

            // REG-OCR-07 / D4: Ninguna contradicción relevante OCR/QR (identidad, importes, tipo, fecha o candidatos incompatibles)
            // puede guardarse directamente en 1 toque sin revisión expresa.
            var advertenciasSinMonedaResuelta = conflictosOcrQr.AdvertenciasCriticas
                .Where(a => !(monedaSeleccionadaManualmente && a.Contains("Contradicción de moneda", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            bool tieneConflictosNoResueltos = conflictosOcrQr.TieneConflictoIdentidad ||
                                              conflictosOcrQr.TieneConflictoImportes ||
                                              conflictosOcrQr.TieneConflictoTipoDocumento ||
                                              conflictosOcrQr.TieneConflictoFecha ||
                                              advertenciasSinMonedaResuelta.Count > 0;

            if (tieneConflictosNoResueltos)
            {
                string resumenConflictos = advertenciasSinMonedaResuelta.Count > 0
                    ? string.Join("\n• ", advertenciasSinMonedaResuelta.Take(4))
                    : "Se detectaron contradicciones o ambigüedades OCR/QR que requieren revisión manual.";

                bool irFormulario = await DisplayAlertAsync(
                    "Revisar contradicciones OCR / QR",
                    $"No se permite guardar directamente sin revisar estos conflictos:\n\n• {resumenConflictos}\n\n" +
                    "Puedes abrir el formulario para verificar los datos y confirmar antes de guardar, o cancelar conservando la captura.",
                    "Revisar en formulario",
                    "Cancelar");

                if (!EsReceiptActualYOperacionVigente(generacion, uid, operacionId, receipt))
                {
                    if (!EsSesionVigente(generacion, uid))
                    {
                        LimpiarSiPerteneceASesionExpirada(generacion, uid);
                    }
                    return;
                }

                var snapTrasConflicto = CapturarInstantaneaOperacion(operacionId, generacion, uid!, receipt, monedaNormalizada, monedaSeleccionadaManualmente);
                if (!instantaneaOperacion.CoincideCon(snapTrasConflicto))
                {
                    return;
                }

                if (irFormulario)
                {
                    bool montoOk = TryResolverImporteDesdeOcr(receipt, monedaNormalizada, out decimal montoTransfer, out _);
                    await TransferirBorradorACrearGastoAsync(
                        receipt,
                        generacion,
                        uid!,
                        operacionId,
                        montoOk ? montoTransfer : 0m,
                        monedaNormalizada,
                        simboloNormalizado,
                        receipt.Subtotal ?? 0m,
                        receipt.TaxAmount ?? 0m,
                        monedaManualOperacion: monedaSeleccionadaManualmente ? monedaNormalizada : null);
                }
                return;
            }

            if (!TryResolverImporteDesdeOcr(receipt, monedaNormalizada, out decimal monto, out string errorMonto))
            {
                bool irFormulario = await DisplayAlertAsync(
                    "Revisar importe del comprobante",
                    $"{errorMonto}\n\nPuedes corregirlo aquí o continuar la revisión en el formulario de gasto.",
                    "Revisar en formulario",
                    "Volver a revisar");

                if (!EsReceiptActualYOperacionVigente(generacion, uid, operacionId, receipt))
                {
                    if (!EsSesionVigente(generacion, uid))
                    {
                        LimpiarSiPerteneceASesionExpirada(generacion, uid);
                    }
                    return;
                }

                if (irFormulario)
                {
                    await TransferirBorradorACrearGastoAsync(
                        receipt,
                        generacion,
                        uid!,
                        operacionId,
                        0m,
                        monedaNormalizada,
                        simboloNormalizado,
                        receipt.Subtotal ?? 0m,
                        receipt.TaxAmount ?? 0m,
                        monedaManualOperacion: monedaSeleccionadaManualmente ? monedaNormalizada : null);
                }
                else
                {
                    TxtOcrMonto.Focus();
                }
                return;
            }

            string tipoComprobante = ResolverTipoComprobanteParaGasto(receipt);
            bool esReciboHonorarios = PoliticaFinancieraGastos.EsReciboPorHonorarios(tipoComprobante);
            bool tieneConceptosNoRepresentables = PoliticaFinancieraGastos.ContieneConceptosAdicionalesNoRepresentables(
                receipt.RawOcrText,
                receipt.ValidationWarnings);

            // Solo considerar "moneda cambiada desde OCR" si OCR realmente reconoció una moneda distinta sin contradicción.
            bool monedaCambiadaDesdeOcr = TryResolverMonedaOcr(receipt, out string monedaOcrOriginal, out _) &&
                                          !conflictosOcrQr.TieneConflictoMoneda &&
                                          !string.Equals(monedaOcrOriginal, monedaNormalizada, StringComparison.OrdinalIgnoreCase);

            var clasificacion = PoliticaFinancieraGastos.ClasificarDesgloseFinanciero(
                total: monto,
                subtotalOcr: receipt.Subtotal,
                igvOcr: receipt.TaxAmount,
                esReciboHonorarios: esReciboHonorarios,
                montoOriginalOcr: receipt.Total,
                monedaCambiadaDesdeOcr: monedaCambiadaDesdeOcr,
                tieneConceptosNoRepresentables: tieneConceptosNoRepresentables);

            decimal subtotalFinal;
            decimal igvFinal;

            if (clasificacion.RequiereRevision)
            {
                bool guardarSoloTotal = await DisplayAlertAsync(
                    PoliticaFinancieraGastos.TituloConfirmacionDesglose,
                    PoliticaFinancieraGastos.MensajeConfirmacionDesglose,
                    PoliticaFinancieraGastos.AccionGuardarSoloTotal,
                    PoliticaFinancieraGastos.AccionVolverARevisar);

                if (!EsReceiptActualYOperacionVigente(generacion, uid, operacionId, receipt))
                {
                    if (!EsSesionVigente(generacion, uid))
                    {
                        LimpiarSiPerteneceASesionExpirada(generacion, uid);
                    }
                    return;
                }

                if (!guardarSoloTotal)
                {
                    // D3 / DEF-PREVAL-02: al cancelar revisión financiera, la confirmación local de moneda se descarta al retornar.
                    return;
                }

                subtotalFinal = 0m;
                igvFinal = 0m;
            }
            else
            {
                subtotalFinal = clasificacion.SubtotalConservable;
                igvFinal = clasificacion.IgvConservable;
            }

            // Sección 23: Revalidar antes de persistir que sesión, comprobante, operación y datos confirmados siguen íntegros.
            if (!EsReceiptActualYOperacionVigente(generacion, uid, operacionId, receipt))
            {
                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarSiPerteneceASesionExpirada(generacion, uid);
                }
                return;
            }

            var instantaneaFinal = CapturarInstantaneaOperacion(operacionId, generacion, uid!, receipt, monedaNormalizada, monedaSeleccionadaManualmente);
            if (!PoliticaOperacionScanit.EsOperacionConfirmadaVigente(
                    confirmacionMonedaLocal,
                    evalMonedaInicial.RequiereSeleccionUsuario,
                    operacionId,
                    generacion,
                    uid,
                    receipt,
                    instantaneaOperacion,
                    instantaneaFinal))
            {
                return;
            }

            var gasto = ConstruirGastoDesdeOcr(
                receipt,
                monto,
                monedaNormalizada,
                simboloNormalizado,
                subtotalFinal,
                igvFinal);

            BtnGuardarGastoDirecto.Text = "Guardando en RendiGastos...";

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
            if (operacionId == Volatile.Read(ref _operacionGuardadoId))
            {
                _procesando = false;
            }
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

        if (_ultimoReceipt is not null &&
            (_receiptGeneracionSesion != generacion ||
             !string.Equals(_receiptUidSesion, uid, StringComparison.Ordinal)))
        {
            LimpiarSiPerteneceASesionExpirada(generacion, uid);
            return;
        }

        var receipt = _ultimoReceipt ?? new ReceiptData();
        long operacionId = Interlocked.Increment(ref _operacionGuardadoId);
        _procesando = true;
        try
        {
            bool monedaValida = TryResolverMonedaEfectiva(receipt, out string monedaNorm, out string simboloNorm, out _);
            string monedaBorrador = monedaValida ? monedaNorm : (receipt.Currency ?? string.Empty);
            string simboloBorrador = monedaValida ? simboloNorm : (receipt.CurrencySymbol ?? string.Empty);

            bool montoValido = TryResolverImporteDesdeOcr(
                receipt,
                monedaValida ? monedaNorm : null,
                out decimal montoBorrador,
                out _);

            decimal subtotalBorrador = receipt.Subtotal ?? 0m;
            decimal igvBorrador = receipt.TaxAmount ?? 0m;
            var snapTransferencia = CapturarInstantaneaOperacion(operacionId, generacion, uid!, receipt, monedaBorrador, false);

            // Si el usuario editó TxtOcrMonto a un valor diferente al total OCR sobre un desglose parcial,
            // evitar que CrearGasto tome el total editado como si fuese el total original OCR del componente parcial.
            bool esDesgloseParcial = (subtotalBorrador > 0m) ^ (igvBorrador > 0m);
            if (montoValido &&
                receipt.Total.HasValue &&
                montoBorrador != receipt.Total.Value &&
                esDesgloseParcial)
            {
                bool guardarSoloTotal = await DisplayAlertAsync(
                    PoliticaFinancieraGastos.TituloConfirmacionDesglose,
                    PoliticaFinancieraGastos.MensajeConfirmacionDesglose,
                    PoliticaFinancieraGastos.AccionGuardarSoloTotal,
                    PoliticaFinancieraGastos.AccionVolverARevisar);

                if (!EsReceiptActualYOperacionVigente(generacion, uid, operacionId, receipt))
                {
                    if (!EsSesionVigente(generacion, uid))
                    {
                        LimpiarSiPerteneceASesionExpirada(generacion, uid);
                    }
                    return;
                }

                if (!snapTransferencia.CoincideCon(CapturarInstantaneaOperacion(operacionId, generacion, uid!, receipt, monedaBorrador, false)))
                {
                    return;
                }

                if (!guardarSoloTotal)
                    return;

                subtotalBorrador = 0m;
                igvBorrador = 0m;
            }

            await TransferirBorradorACrearGastoAsync(
                receipt,
                generacion,
                uid!,
                operacionId,
                montoValido ? montoBorrador : 0m,
                monedaBorrador,
                simboloBorrador,
                subtotalBorrador,
                igvBorrador,
                monedaManualOperacion: null);
        }
        finally
        {
            if (operacionId == Volatile.Read(ref _operacionGuardadoId))
            {
                _procesando = false;
            }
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
        _receiptGeneracionSesion = 0;
        _receiptUidSesion = null;
        _montoTextoInicialOcr = null;
        _origenMonedaReceipt = OrigenMonedaScanit.Desconocida;
        _monedaConfirmadaUsuario = null;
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

internal static class ControlBorradorScanit
{
    // Serializa las operaciones de transferencia y limpieza condicional originadas en Scanit.
    // No almacena ningún dato de usuario, sesión ni OCR.
    private static readonly object TransferSync = new();

    internal static bool IntentarEstablecerBorradorSeguro(
        IGastoServicio gastoServicio,
        Gasto borrador,
        long generacionEsperada,
        string uidEsperado,
        Func<bool> precondicionVigente)
    {
        if (gastoServicio is null || borrador is null || string.IsNullOrWhiteSpace(borrador.Comprobante?.Id))
            return false;

        lock (TransferSync)
        {
            if (!precondicionVigente())
                return false;

            if (gastoServicio is GastoServicio concreto)
            {
                return concreto.TryEstablecerBorradorScanit(borrador, generacionEsperada, uidEsperado);
            }

            gastoServicio.BorradorScanit = borrador;
            return true;
        }
    }

    internal static bool IntentarLimpiarBorradorSiPerteneceAOperacion(
        IGastoServicio gastoServicio,
        Gasto borradorEsperado,
        long generacionEsperada,
        string uidEsperado,
        Func<bool> operacionSigueVigente,
        Func<bool> sesionSigueVigente)
    {
        if (gastoServicio is null || borradorEsperado is null)
            return false;

        string? comprobanteIdEsperado = borradorEsperado.Comprobante?.Id;
        if (string.IsNullOrWhiteSpace(comprobanteIdEsperado))
            return false;

        lock (TransferSync)
        {
            if (!operacionSigueVigente() || !sesionSigueVigente())
                return false;

            // Inspeccionar sin consumir jamás el borrador (Sección 18).
            var actual = gastoServicio.BorradorScanit;
            if (actual is null ||
                !ReferenceEquals(actual, borradorEsperado) ||
                !string.Equals(actual.Comprobante?.Id, comprobanteIdEsperado, StringComparison.Ordinal))
            {
                return false;
            }

            if (gastoServicio is GastoServicio concreto)
            {
                return concreto.TryEstablecerBorradorScanit(null, generacionEsperada, uidEsperado);
            }

            gastoServicio.BorradorScanit = null;
            return true;
        }
    }
}

internal readonly record struct EvaluacionMonedaInicialScanit(
    bool RequiereSeleccionUsuario,
    string MonedaOcr,
    string SimboloOcr);

internal readonly record struct ConfirmacionMonedaOperacionScanit(
    long OperacionId,
    long GeneracionSesion,
    string Uid,
    ReceiptData ReceiptRef,
    string Moneda,
    string Simbolo,
    bool EsManual);

internal readonly record struct InstantaneaOperacionScanit(
    long OperacionId,
    long GeneracionSesion,
    string Uid,
    ReceiptData ReceiptRef,
    string TextoMonto,
    string Descripcion,
    DateTime Fecha,
    string MonedaConfirmada,
    bool MonedaConfirmadaManualmente,
    string RucEmisor,
    string SerieNumero,
    ReceiptDocumentType TipoDocumento)
{
    internal bool CoincideCon(InstantaneaOperacionScanit otra)
    {
        return OperacionId == otra.OperacionId &&
               GeneracionSesion == otra.GeneracionSesion &&
               string.Equals(Uid, otra.Uid, StringComparison.Ordinal) &&
               ReferenceEquals(ReceiptRef, otra.ReceiptRef) &&
               string.Equals(TextoMonto, otra.TextoMonto, StringComparison.Ordinal) &&
               string.Equals(Descripcion, otra.Descripcion, StringComparison.Ordinal) &&
               Fecha.Date == otra.Fecha.Date &&
               string.Equals(MonedaConfirmada, otra.MonedaConfirmada, StringComparison.OrdinalIgnoreCase) &&
               MonedaConfirmadaManualmente == otra.MonedaConfirmadaManualmente &&
               string.Equals(RucEmisor, otra.RucEmisor, StringComparison.Ordinal) &&
               string.Equals(SerieNumero, otra.SerieNumero, StringComparison.Ordinal) &&
               TipoDocumento == otra.TipoDocumento;
    }
}

internal static class PoliticaOperacionScanit
{
    internal static EvaluacionMonedaInicialScanit EvaluarMonedaInicialOperacion(
        ReceiptData receipt,
        ResultadoConflictosOcrQr conflictosOcrQr)
    {
        if (receipt is null)
        {
            return new EvaluacionMonedaInicialScanit(true, string.Empty, string.Empty);
        }

        string monedaOcr = string.Empty;
        string simboloOcr = string.Empty;
        bool tieneMonedaOcr = !string.IsNullOrWhiteSpace(receipt.Currency)
            ? PoliticaFinancieraGastos.TryNormalizarMonedaSoportada(receipt.Currency, out monedaOcr, out simboloOcr)
            : PoliticaFinancieraGastos.TryNormalizarMonedaSoportada(receipt.CurrencySymbol, out monedaOcr, out simboloOcr);

        bool monedaDudosaOContradictoria = conflictosOcrQr.TieneConflictoMoneda ||
                                           receipt.IsFieldDoubtful(ReceiptFieldNames.Currency);

        if (!tieneMonedaOcr || monedaDudosaOContradictoria)
        {
            return new EvaluacionMonedaInicialScanit(true, string.Empty, string.Empty);
        }

        return new EvaluacionMonedaInicialScanit(false, monedaOcr, simboloOcr);
    }

    internal static bool TryProcesarSeleccionMonedaOperacion(
        string? opcionActionSheet,
        long operacionId,
        long generacionSesion,
        string uid,
        ReceiptData receipt,
        out ConfirmacionMonedaOperacionScanit? confirmacion,
        out bool irAFormulario)
    {
        confirmacion = null;
        irAFormulario = false;

        if (string.IsNullOrWhiteSpace(opcionActionSheet) ||
            string.Equals(opcionActionSheet, "Cancelar", StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(opcionActionSheet, "Revisar en formulario", StringComparison.Ordinal))
        {
            irAFormulario = true;
            return true;
        }

        if (opcionActionSheet.StartsWith("PEN", StringComparison.OrdinalIgnoreCase))
        {
            confirmacion = new ConfirmacionMonedaOperacionScanit(
                operacionId, generacionSesion, uid, receipt, "PEN", "S/", EsManual: true);
            return true;
        }

        if (opcionActionSheet.StartsWith("USD", StringComparison.OrdinalIgnoreCase))
        {
            confirmacion = new ConfirmacionMonedaOperacionScanit(
                operacionId, generacionSesion, uid, receipt, "USD", "$", EsManual: true);
            return true;
        }

        return false;
    }

    internal static bool EsOperacionConfirmadaVigente(
        ConfirmacionMonedaOperacionScanit? confirmacionMoneda,
        bool requirioSeleccionUsuario,
        long operacionActualId,
        long generacionActual,
        string? uidActual,
        ReceiptData? receiptActual,
        InstantaneaOperacionScanit snapInicial,
        InstantaneaOperacionScanit snapFinal)
    {
        if (string.IsNullOrWhiteSpace(uidActual) ||
            string.Equals(uidActual, "usuario_local", StringComparison.OrdinalIgnoreCase) ||
            receiptActual is null)
        {
            return false;
        }

        if (requirioSeleccionUsuario)
        {
            if (!confirmacionMoneda.HasValue)
                return false;

            var conf = confirmacionMoneda.Value;
            if (conf.OperacionId != operacionActualId ||
                conf.GeneracionSesion != generacionActual ||
                !string.Equals(conf.Uid, uidActual, StringComparison.Ordinal) ||
                !ReferenceEquals(conf.ReceiptRef, receiptActual) ||
                !PoliticaFinancieraGastos.TryNormalizarMonedaSoportada(conf.Moneda, out _, out _))
            {
                return false;
            }
        }

        return snapInicial.CoincideCon(snapFinal);
    }
}
