using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Storage;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;
#if ANDROID
using AndroidX.Activity;
using AndroidX.Activity.Result;
using AndroidX.Activity.Result.Contract;
#elif WINDOWS
using Windows.Storage.Pickers;
#endif

namespace RendiGastos.Servicios.Rendiciones;

/// <summary>
/// Servicio seguro de generación, visualización, guardado y compartición de PDF
/// corporativo de rendiciones de gastos para INTAI S.A.C. (PDF-01E).
/// Genera un informe administrativo 100 % offline con datos reales de SQLite,
/// conservando los comprobantes digitales de forma independiente en RendiGastos.
/// </summary>
public sealed class RendicionPdfServicio : IRendicionPdfServicio
{
    public const long MargenEspacioLibreMinimoBytes = 5L * 1024L * 1024L;
    public const string SubdirectorioPdfPrivado = "pdf_rendiciones";
    private const decimal ToleranciaCoherenciaCentimo = 0.01m;

    private readonly IRendicionServicio _rendicionServicio;
    private readonly IAutenticacionServicio _autenticacion;
    private readonly Func<string?> _obtenerCacheDirectory;
    private readonly Func<string, long?> _obtenerEspacioLibreBytes;

    public RendicionPdfServicio(
        IRendicionServicio rendicionServicio,
        IAutenticacionServicio autenticacion,
        AlmacenamientoComprobantesServicio almacenamientoComprobantes)
        : this(
            rendicionServicio,
            autenticacion,
            almacenamientoComprobantes,
            () => ObtenerDirectorioCacheSeguro(),
            AlmacenamientoComprobantesServicio.ObtenerEspacioLibrePorDefecto)
    {
    }

    public RendicionPdfServicio(
        IRendicionServicio rendicionServicio,
        IAutenticacionServicio autenticacion,
        AlmacenamientoComprobantesServicio almacenamientoComprobantes,
        string cacheDirectoryOverride,
        Func<string, long?>? obtenerEspacioLibreBytes = null)
        : this(
            rendicionServicio,
            autenticacion,
            almacenamientoComprobantes,
            () => cacheDirectoryOverride,
            obtenerEspacioLibreBytes ?? AlmacenamientoComprobantesServicio.ObtenerEspacioLibrePorDefecto)
    {
    }

    private RendicionPdfServicio(
        IRendicionServicio rendicionServicio,
        IAutenticacionServicio autenticacion,
        AlmacenamientoComprobantesServicio almacenamientoComprobantes,
        Func<string?> obtenerCacheDirectory,
        Func<string, long?> obtenerEspacioLibreBytes)
    {
        _rendicionServicio = rendicionServicio ?? throw new ArgumentNullException(nameof(rendicionServicio));
        _autenticacion = autenticacion ?? throw new ArgumentNullException(nameof(autenticacion));
        ArgumentNullException.ThrowIfNull(almacenamientoComprobantes);
        _obtenerCacheDirectory = obtenerCacheDirectory;
        _obtenerEspacioLibreBytes = obtenerEspacioLibreBytes;
    }

    private static string? ObtenerDirectorioCacheSeguro()
    {
        try
        {
            var dir = FileSystem.CacheDirectory;
            return string.IsNullOrWhiteSpace(dir) ? null : dir;
        }
        catch
        {
            return null;
        }
    }

    private bool EsSesionVigente(long? generacionEsperada, string uidSeguro)
    {
        if (!AlmacenamientoComprobantesServicio.TryValidarUidSeguro(uidSeguro, out _))
            return false;

        if (_autenticacion is AutenticacionServicio authConcreto)
        {
            if (generacionEsperada.HasValue)
                return authConcreto.EsSesionVigente(generacionEsperada.Value, uidSeguro);

            return authConcreto.TieneSesionValida() &&
                   string.Equals(authConcreto.ObtenerUidActual(), uidSeguro, StringComparison.Ordinal);
        }

        return string.Equals(_autenticacion.ObtenerUidActual(), uidSeguro, StringComparison.Ordinal);
    }

    private bool TryObtenerUidVigente(long? generacionEsperada, string? uidEsperado, out string uidSeguro, out long? generacionEfectiva)
    {
        uidSeguro = string.Empty;
        generacionEfectiva = generacionEsperada;

        if (_autenticacion is AutenticacionServicio authConcreto)
        {
            if (generacionEsperada.HasValue)
            {
                if (!AlmacenamientoComprobantesServicio.TryValidarUidSeguro(uidEsperado, out var uidNorm) ||
                    !authConcreto.EsSesionVigente(generacionEsperada.Value, uidNorm))
                {
                    return false;
                }

                uidSeguro = uidNorm;
                generacionEfectiva = generacionEsperada.Value;
                return true;
            }

            var (gen, uidAct) = authConcreto.ObtenerInstantaneaSesion();
            if (!AlmacenamientoComprobantesServicio.TryValidarUidSeguro(uidAct, out var uidActNorm) ||
                !authConcreto.EsSesionVigente(gen, uidActNorm))
            {
                return false;
            }

            uidSeguro = uidActNorm;
            generacionEfectiva = gen;
            return true;
        }

        string? uidActual = !string.IsNullOrWhiteSpace(uidEsperado) ? uidEsperado : _autenticacion.ObtenerUidActual();
        if (!AlmacenamientoComprobantesServicio.TryValidarUidSeguro(uidActual, out var uidValido))
            return false;

        if (!string.Equals(_autenticacion.ObtenerUidActual(), uidValido, StringComparison.Ordinal))
            return false;

        uidSeguro = uidValido;
        return true;
    }

    public async Task<ResultadoGeneracionPdf> GenerarPdfRendicionAsync(
        string rendicionId,
        long? generacionSesionEsperada = null,
        string? uidEsperado = null,
        CancellationToken cancellationToken = default,
        OpcionesGeneracionPdf? opciones = null)
    {
        bool incluirDetalleProductos = opciones?.IncluirDetalleProductos ?? false;

        if (string.IsNullOrWhiteSpace(rendicionId))
        {
            return FalloGeneracion("No se especificó una rendición válida para generar el PDF.");
        }

        if (!TryObtenerUidVigente(generacionSesionEsperada, uidEsperado, out var uidSeguro, out var generacionEfectiva))
        {
            return FalloGeneracion("La sesión no es válida o cambió. Inicia sesión nuevamente.");
        }

        string? rutaTemp = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 1. Obtener instantánea coherente desde SQLite y perfil local offline.
            var detalle = await _rendicionServicio.ObtenerDetalleRendicionAsync(rendicionId.Trim()).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (!EsSesionVigente(generacionEfectiva, uidSeguro))
                return CanceladoPorSesion();

            if (detalle is null ||
                !string.Equals(detalle.Rendicion.UsuarioId, uidSeguro, StringComparison.Ordinal))
            {
                return FalloGeneracion("La rendición solicitada no existe o no pertenece a tu sesión actual.");
            }

            // 2. Verificar pertenencia de todos los gastos asociados y coherencia financiera estricta.
            if (!ValidarPropiedadYCoherenciaFinanciera(detalle, uidSeguro, out string errorCoherencia))
            {
                return FalloGeneracion(errorCoherencia);
            }

            // 3. Obtener perfil local del trabajador (100 % offline).
            var perfil = await _autenticacion.ObtenerPerfilAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!EsSesionVigente(generacionEfectiva, uidSeguro))
                return CanceladoPorSesion();

            string nombreTrabajador = !string.IsNullOrWhiteSpace(perfil?.NombreCompleto)
                ? perfil.NombreCompleto.Trim()
                : "No registrado";
            string? correoTrabajador = !string.IsNullOrWhiteSpace(perfil?.Correo) &&
                                       !string.Equals(perfil.Correo.Trim(), nombreTrabajador, StringComparison.OrdinalIgnoreCase)
                ? perfil.Correo.Trim()
                : (!string.IsNullOrWhiteSpace(perfil?.Correo) ? perfil.Correo.Trim() : null);

            // 4. Preparar directorio privado seguro y verificar espacio disponible.
            if (!TryPrepararDirectorioPdfUsuario(uidSeguro, out var dirPdfUsuario, out string errorDir))
            {
                return FalloGeneracion(errorDir);
            }

            LimpiarPdfsTemporalesAntiguos(dirPdfUsuario);

            long? espacioLibre = ConsultarEspacioLibreSeguro(dirPdfUsuario);
            if (espacioLibre.HasValue && espacioLibre.Value < MargenEspacioLibreMinimoBytes)
            {
                return FalloGeneracion("No hay espacio disponible suficiente en el dispositivo para generar el informe PDF.");
            }

            // 5. Procesar datos administrativos y financieros de los gastos sin cargar ni decodificar imágenes.
            // Los comprobantes digitales se conservan individualmente en RendiGastos.
            DateTime ahora = DateTime.Now;
            string codigoRendicion = ConstruirCodigoRendicion(detalle.Rendicion.Id);
            string nombreArchivo = ConstruirNombreArchivoSeguro(codigoRendicion, ahora);

            var gastosOrdenados = detalle.Gastos
                .OrderBy(g => g.Fecha)
                .ThenBy(g => g.Id, StringComparer.Ordinal)
                .ToList();

            var filasPdf = new List<FilaGastoPdf>(gastosOrdenados.Count);

            for (int i = 0; i < gastosOrdenados.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!EsSesionVigente(generacionEfectiva, uidSeguro))
                    return CanceladoPorSesion();

                var gasto = gastosOrdenados[i];
                int numGasto = i + 1;
                string monedaGasto = NormalizarMoneda(gasto.Moneda);
                string simboloGasto = SimboloMoneda(monedaGasto);

                var (textoSub, textoIgv, requiereRevision) = FormatearDesgloseTributario(gasto.Comprobante, simboloGasto);
                string textoTotal = $"{simboloGasto} {gasto.Monto:N2}";

                string tipoComp = !string.IsNullOrWhiteSpace(gasto.Comprobante?.TipoComprobante)
                    ? gasto.Comprobante.TipoComprobante.Trim()
                    : "No especificado";
                string serieNum = gasto.Comprobante?.SerieNumero?.Trim() ?? string.Empty;
                string ruc = gasto.Comprobante?.RucEmisor?.Trim() ?? string.Empty;
                string proveedor = gasto.Comprobante?.RazonSocialEmisor?.Trim() ?? string.Empty;
                string categoria = !string.IsNullOrWhiteSpace(gasto.Categoria?.Nombre)
                    ? gasto.Categoria.Nombre.Trim()
                    : "Servicios y Otros";

                DateTime? fechaComprobante = gasto.Comprobante is not null &&
                                             gasto.Comprobante.FechaEmision != default &&
                                             gasto.Comprobante.FechaEmision.Year >= 2000
                    ? gasto.Comprobante.FechaEmision
                    : null;

                filasPdf.Add(new FilaGastoPdf(
                    Correlativo: numGasto,
                    Fecha: gasto.Fecha,
                    FechaComprobante: fechaComprobante,
                    Categoria: categoria,
                    Descripcion: string.IsNullOrWhiteSpace(gasto.Descripcion) ? "Sin descripción" : gasto.Descripcion.Trim(),
                    Proveedor: proveedor,
                    RucEmisor: ruc,
                    TipoComprobante: tipoComp,
                    SerieNumero: serieNum,
                    MonedaCodigo: monedaGasto,
                    SimboloMoneda: simboloGasto,
                    MontoTotalGasto: gasto.Monto,
                    TextoSubtotal: textoSub,
                    TextoIgv: textoIgv,
                    TextoTotal: textoTotal,
                    DesgloseRequiereRevision: requiereRevision,
                    ReferenciaAnexo: string.Empty,
                    ItemsResumen: incluirDetalleProductos ? gasto.Comprobante?.ItemsResumen?.Trim() : null));
            }

            var resumenesPorMoneda = ConstruirResumenesFinancieros(detalle, gastosOrdenados);
            string periodoGastos = gastosOrdenados.Count > 0
                ? (gastosOrdenados[0].Fecha.Date == gastosOrdenados[^1].Fecha.Date
                    ? gastosOrdenados[0].Fecha.ToString("dd/MM/yyyy")
                    : $"{gastosOrdenados[0].Fecha:dd/MM/yyyy} al {gastosOrdenados[^1].Fecha:dd/MM/yyyy}")
                : detalle.Rendicion.FechaCreacion.ToString("dd/MM/yyyy");

            string etiquetaMonedaGeneral = detalle.EsMultimonedaHistorico
                ? "PEN y USD (histórico mixto)"
                : (resumenesPorMoneda.Count > 0 ? resumenesPorMoneda[0].EtiquetaMoneda : EtiquetaMoneda(NormalizarMoneda(detalle.Rendicion.Moneda)));

            var clasificacion = ResolverClasificacionDocumental(detalle.Rendicion.Estado);

            var datosDocumento = new DocumentoRendicionPdfDatos(
                CodigoRendicion: codigoRendicion,
                TituloRendicion: detalle.Rendicion.Titulo?.Trim() ?? string.Empty,
                DescripcionRendicion: detalle.Rendicion.Descripcion?.Trim() ?? string.Empty,
                EstadoRealEtiqueta: clasificacion.EtiquetaEstadoVisible,
                EstadoCrudo: detalle.Rendicion.Estado ?? "Borrador",
                FechaCreacion: detalle.Rendicion.FechaCreacion,
                FechaEnvio: detalle.Rendicion.FechaEnvio,
                FechaGeneracion: ahora,
                NombreTrabajador: nombreTrabajador,
                CorreoTrabajador: correoTrabajador,
                PeriodoGastos: periodoGastos,
                EtiquetaMonedaGeneral: etiquetaMonedaGeneral,
                CantidadGastos: gastosOrdenados.Count,
                EsMultimonedaHistorico: detalle.EsMultimonedaHistorico,
                TieneDocumentacionIncompleta: false,
                FilasGastos: filasPdf,
                ResumenesPorMoneda: resumenesPorMoneda,
                Anexos: Array.Empty<AnexoPdfItem>(),
                IncluirDetalleProductos: incluirDetalleProductos,
                TipoDocumento: clasificacion.TipoDocumento,
                TituloDocumento: clasificacion.TituloDocumento,
                SubtituloIdentificacion: clasificacion.SubtituloIdentificacion,
                NotaDocumental: clasificacion.NotaDocumental,
                EncabezadoRecurrente: clasificacion.EncabezadoRecurrente);

            // 6. Escritura segura mediante archivo temporal y publicación atómica.
            string rutaFinal = ObtenerRutaUnicaSinSobrescribir(dirPdfUsuario, nombreArchivo);
            rutaTemp = Path.Combine(dirPdfUsuario, $".{Path.GetFileNameWithoutExtension(rutaFinal)}_{Guid.NewGuid():N}.tmp");

            int cantidadPaginas = 0;

            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var fs = new FileStream(rutaTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: false);
                var motor = new RendicionPdfMotor();
                cantidadPaginas = motor.Generar(datosDocumento, fs, cancellationToken);
                fs.Flush(flushToDisk: true);
            }, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            if (!EsSesionVigente(generacionEfectiva, uidSeguro))
            {
                EliminarArchivoTemporalSeguro(rutaTemp);
                return CanceladoPorSesion();
            }

            if (!VerificarCabeceraPdfValida(rutaTemp))
            {
                EliminarArchivoTemporalSeguro(rutaTemp);
                return FalloGeneracion("No se pudo verificar la integridad del archivo PDF generado.");
            }

            File.Move(rutaTemp, rutaFinal, overwrite: false);
            rutaTemp = null;

            var infoFinal = new FileInfo(rutaFinal);
            if (!infoFinal.Exists || infoFinal.Length < 100)
            {
                return FalloGeneracion("No se pudo confirmar la creación del archivo PDF.");
            }

            return new ResultadoGeneracionPdf(
                Exito: true,
                RutaArchivoPdf: rutaFinal,
                NombreArchivoSugerido: Path.GetFileName(rutaFinal),
                TamanoBytes: infoFinal.Length,
                CantidadPaginas: cantidadPaginas,
                TieneDocumentacionIncompleta: false,
                AnexosIncluidos: 0,
                AnexosSinImagen: 0,
                AnexosIncompletos: 0,
                MensajeError: null,
                Cancelado: false,
                IncluyeDetalleProductos: incluirDetalleProductos,
                TipoDocumento: clasificacion.TipoDocumento);
        }
        catch (OperationCanceledException)
        {
            EliminarArchivoTemporalSeguro(rutaTemp);
            return new ResultadoGeneracionPdf(
                Exito: false,
                RutaArchivoPdf: null,
                NombreArchivoSugerido: null,
                TamanoBytes: 0,
                CantidadPaginas: 0,
                TieneDocumentacionIncompleta: false,
                AnexosIncluidos: 0,
                AnexosSinImagen: 0,
                AnexosIncompletos: 0,
                MensajeError: "La generación del PDF fue cancelada.",
                Cancelado: true);
        }
        catch (IOException ex)
        {
            EliminarArchivoTemporalSeguro(rutaTemp);
            Debug.WriteLine($"[PDF01] Error E/S generando PDF ({ex.GetType().Name}).");
            return FalloGeneracion(EsErrorEspacioInsuficiente(ex)
                ? "No hay espacio disponible suficiente en el dispositivo para guardar el PDF."
                : "No se pudo escribir el archivo PDF en el almacenamiento local.");
        }
        catch (UnauthorizedAccessException ex)
        {
            EliminarArchivoTemporalSeguro(rutaTemp);
            Debug.WriteLine($"[PDF01] Error de permisos generando PDF ({ex.GetType().Name}).");
            return FalloGeneracion("No se cuenta con permisos para crear el informe PDF en el directorio temporal.");
        }
        catch (Exception ex)
        {
            EliminarArchivoTemporalSeguro(rutaTemp);
            Debug.WriteLine($"[PDF01] Error controlado generando PDF ({ex.GetType().Name}).");
            return FalloGeneracion("Ocurrió un problema al generar el PDF de la rendición. Intenta nuevamente.");
        }
    }

    public async Task<ResultadoAccionPdf> AbrirPdfAsync(string rutaPdf, string? titulo = null)
    {
        if (!TryValidarRutaPdfPrivadaUsuarioActual(rutaPdf, out var rutaCanon))
        {
            return new ResultadoAccionPdf(false, false, null, "El archivo PDF solicitado no está disponible para tu sesión actual.");
        }

        try
        {
            var solicitud = new OpenFileRequest(
                string.IsNullOrWhiteSpace(titulo) ? "Rendición de gastos" : titulo.Trim(),
                new ReadOnlyFile(rutaCanon, "application/pdf"));

            bool abierto = await MainThread.InvokeOnMainThreadAsync(() => Launcher.Default.OpenAsync(solicitud)).ConfigureAwait(false);
            if (!abierto)
            {
                return new ResultadoAccionPdf(
                    false,
                    false,
                    null,
                    "No se encontró una aplicación instalada para abrir archivos PDF. Puedes usar Guardar PDF o Compartir PDF.");
            }

            return new ResultadoAccionPdf(true, false, rutaCanon, "PDF abierto correctamente.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PDF01] Error abriendo PDF ({ex.GetType().Name}).");
            return new ResultadoAccionPdf(
                false,
                false,
                null,
                "No se encontró una aplicación compatible para abrir PDF en este dispositivo. Puedes guardarlo o compartirlo.");
        }
    }

    public async Task<ResultadoAccionPdf> CompartirPdfAsync(string rutaPdf, string? titulo = null)
    {
        if (!TryValidarRutaPdfPrivadaUsuarioActual(rutaPdf, out var rutaCanon))
        {
            return new ResultadoAccionPdf(false, false, null, "El archivo PDF solicitado no está disponible para tu sesión actual.");
        }

        try
        {
            var solicitud = new ShareFileRequest
            {
                Title = string.IsNullOrWhiteSpace(titulo) ? "Compartir rendición de gastos (PDF)" : titulo.Trim(),
                File = new ShareFile(rutaCanon, "application/pdf")
            };

            await MainThread.InvokeOnMainThreadAsync(() => Share.Default.RequestAsync(solicitud)).ConfigureAwait(false);
            return new ResultadoAccionPdf(true, false, rutaCanon, "Hoja de compartición abierta.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PDF01] Error compartiendo PDF ({ex.GetType().Name}).");
            return new ResultadoAccionPdf(false, false, null, "No se pudo abrir la opción de compartir en este dispositivo.");
        }
    }

    public async Task<ResultadoAccionPdf> GuardarPdfAsync(
        string rutaPdf,
        string nombreSugerido,
        CancellationToken cancellationToken = default)
    {
        if (!TryValidarRutaPdfPrivadaUsuarioActual(rutaPdf, out var rutaCanon))
        {
            return new ResultadoAccionPdf(false, false, null, "El archivo PDF solicitado no está disponible para tu sesión actual.");
        }

        string nombreSeguro = SanitizarNombrePdf(nombreSugerido);

#if ANDROID
        return await GuardarPdfAndroidSafAsync(rutaCanon, nombreSeguro, cancellationToken).ConfigureAwait(false);
#elif WINDOWS
        return await GuardarPdfWindowsPickerAsync(rutaCanon, nombreSeguro, cancellationToken).ConfigureAwait(false);
#else
        await Task.CompletedTask;
        return new ResultadoAccionPdf(false, false, null, "El guardado interactivo no está disponible en esta plataforma.");
#endif
    }

#if ANDROID
    private sealed class CreateDocumentCallback(Action<Android.Net.Uri?> onResult) : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result)
        {
            onResult(result as Android.Net.Uri);
        }
    }

    private static async Task<ResultadoAccionPdf> GuardarPdfAndroidSafAsync(
        string rutaCanon,
        string nombreSeguro,
        CancellationToken cancellationToken)
    {
        try
        {
            var activity = Platform.CurrentActivity as ComponentActivity;
            if (activity is null)
            {
                return new ResultadoAccionPdf(false, false, null, "No se pudo abrir el selector de archivos de Android.");
            }

            var tcs = new TaskCompletionSource<Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ActivityResultLauncher? launcher = null;

            using var regCancel = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                string key = $"rg_save_pdf_{Guid.NewGuid():N}";
                var contract = new ActivityResultContracts.CreateDocument("application/pdf");
                var callback = new CreateDocumentCallback(uri => tcs.TrySetResult(uri));
                launcher = activity.ActivityResultRegistry.Register(key, contract, callback);
                launcher.Launch(nombreSeguro);
            }).ConfigureAwait(false);

            Android.Net.Uri? uriDestino;
            try
            {
                uriDestino = await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                if (launcher is not null)
                {
                    await MainThread.InvokeOnMainThreadAsync(() =>
                    {
                        try { launcher.Unregister(); } catch { }
                    }).ConfigureAwait(false);
                }
            }

            if (uriDestino is null)
            {
                return new ResultadoAccionPdf(false, true, null, "Guardado cancelado por el usuario.");
            }

            using var origen = new FileStream(rutaCanon, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            using var destino = activity.ContentResolver?.OpenOutputStream(uriDestino, "w");
            if (destino is null)
            {
                return new ResultadoAccionPdf(false, false, null, "No se pudo abrir la ubicación seleccionada para guardar el PDF.");
            }

            await origen.CopyToAsync(destino, 81920, cancellationToken).ConfigureAwait(false);
            await destino.FlushAsync(cancellationToken).ConfigureAwait(false);

            return new ResultadoAccionPdf(true, false, nombreSeguro, $"PDF guardado correctamente ({nombreSeguro}).");
        }
        catch (OperationCanceledException)
        {
            return new ResultadoAccionPdf(false, true, null, "Guardado cancelado.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PDF01] Error guardando PDF en Android ({ex.GetType().Name}).");
            return new ResultadoAccionPdf(false, false, null, "No se pudo guardar el archivo PDF en la ubicación seleccionada.");
        }
    }
#endif

#if WINDOWS
    private static async Task<ResultadoAccionPdf> GuardarPdfWindowsPickerAsync(
        string rutaCanon,
        string nombreSeguro,
        CancellationToken cancellationToken)
    {
        try
        {
            var archivoDestino = await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var picker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = Path.GetFileNameWithoutExtension(nombreSeguro)
                };
                picker.FileTypeChoices.Add("Documento PDF", new List<string> { ".pdf" });

                var mauiWindow = Application.Current?.Windows.FirstOrDefault();
                if (mauiWindow?.Handler?.PlatformView is Microsoft.UI.Xaml.Window winWindow)
                {
                    var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(winWindow);
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                }

                return await picker.PickSaveFileAsync().AsTask().ConfigureAwait(false);
            }).ConfigureAwait(false);

            if (archivoDestino is null)
            {
                return new ResultadoAccionPdf(false, true, null, "Guardado cancelado por el usuario.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            await using var origen = new FileStream(rutaCanon, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await using var destino = await archivoDestino.OpenStreamForWriteAsync().ConfigureAwait(false);
            destino.SetLength(0);
            await origen.CopyToAsync(destino, 81920, cancellationToken).ConfigureAwait(false);
            await destino.FlushAsync(cancellationToken).ConfigureAwait(false);

            return new ResultadoAccionPdf(true, false, archivoDestino.Name, $"PDF guardado correctamente ({archivoDestino.Name}).");
        }
        catch (OperationCanceledException)
        {
            return new ResultadoAccionPdf(false, true, null, "Guardado cancelado.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PDF01] Error guardando PDF en Windows ({ex.GetType().Name}).");
            return new ResultadoAccionPdf(false, false, null, "No se pudo guardar el archivo PDF en la ubicación seleccionada.");
        }
    }
#endif

    // =========================================================================
    // REGLAS FINANCIERAS Y VALIDACIONES PURAS
    // =========================================================================

    public static bool ValidarPropiedadYCoherenciaFinanciera(
        RendicionDetalleInfo detalle,
        string uidSeguro,
        out string mensajeError)
    {
        mensajeError = string.Empty;
        if (detalle is null || detalle.Rendicion is null)
        {
            mensajeError = "No se encontró información válida de la rendición.";
            return false;
        }

        var rend = detalle.Rendicion;
        if (!string.Equals(rend.UsuarioId, uidSeguro, StringComparison.Ordinal))
        {
            mensajeError = "La rendición no pertenece a la sesión de usuario vigente.";
            return false;
        }

        foreach (var gasto in detalle.Gastos)
        {
            if (!string.Equals(gasto.UsuarioId, uidSeguro, StringComparison.Ordinal))
            {
                mensajeError = "Se detectó un gasto asociado que pertenece a otro usuario. Exportación detenida.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(gasto.RendicionId) &&
                !string.Equals(gasto.RendicionId, rend.Id, StringComparison.Ordinal))
            {
                mensajeError = "Se detectó una inconsistencia en los gastos vinculados a la rendición. Exportación detenida sin modificar datos.";
                return false;
            }

            if (gasto.Monto < 0m)
            {
                mensajeError = "Se detectó un importe negativo inválido en la rendición. Exportación detenida sin modificar datos.";
                return false;
            }
        }

        if (detalle.Gastos.Count == 0)
        {
            if (Math.Abs(rend.Total) > ToleranciaCoherenciaCentimo || rend.CantidadGastos > 0)
            {
                mensajeError = "Inconsistencia financiera detectada: la rendición registra importes o cantidad de gastos sin registros asociados. Exportación detenida sin modificar datos.";
                return false;
            }

            return true;
        }

        if (rend.CantidadGastos > 0 && rend.CantidadGastos != detalle.Gastos.Count)
        {
            mensajeError = "Inconsistencia financiera detectada: la cantidad de gastos persistida no coincide con los gastos asociados. Exportación detenida sin modificar datos.";
            return false;
        }

        decimal sumaPen = 0m;
        decimal sumaUsd = 0m;
        int cantPen = 0;
        int cantUsd = 0;
        foreach (var g in detalle.Gastos)
        {
            if (string.Equals(NormalizarMoneda(g.Moneda), "USD", StringComparison.Ordinal))
            {
                sumaUsd += g.Monto;
                cantUsd++;
            }
            else
            {
                sumaPen += g.Monto;
                cantPen++;
            }
        }

        if (cantPen > 0 && cantUsd > 0)
        {
            // Rendición histórica mixta: validar que los subtotales por moneda coincidan sin combinar PEN y USD.
            if (Math.Abs(sumaPen - detalle.TotalPen) > ToleranciaCoherenciaCentimo ||
                Math.Abs(sumaUsd - detalle.TotalUsd) > ToleranciaCoherenciaCentimo)
            {
                mensajeError = "Inconsistencia financiera detectada en los subtotales históricos por moneda. Exportación detenida sin modificar datos.";
                return false;
            }

            return true;
        }

        decimal sumaUnica = cantUsd > 0 ? sumaUsd : sumaPen;
        if (Math.Abs(sumaUnica - rend.Total) > ToleranciaCoherenciaCentimo)
        {
            mensajeError = "Inconsistencia financiera detectada: la suma real de los gastos asociados no coincide con el total persistido de la rendición. Exportación detenida sin modificar datos.";
            return false;
        }

        return true;
    }

    public static (string TextoSubtotal, string TextoIgv, bool RequiereRevision) FormatearDesgloseTributario(
        Comprobante? comprobante,
        string simboloMoneda)
    {
        if (comprobante is null)
            return ("No registrado", "No registrado", false);

        bool esRxH = EsReciboPorHonorarios(comprobante.TipoComprobante);
        decimal subtotal = comprobante.Subtotal;
        decimal igv = comprobante.Igv;
        bool revisar = false;

        string textoSub;
        if (subtotal > 0m)
        {
            textoSub = $"{simboloMoneda} {subtotal:N2}";
        }
        else if (subtotal < 0m)
        {
            textoSub = $"{simboloMoneda} {subtotal:N2} (revisar)";
            revisar = true;
        }
        else
        {
            textoSub = "No registrado";
        }

        string textoIgv;
        if (igv > 0m)
        {
            if (esRxH)
            {
                textoIgv = $"{simboloMoneda} {igv:N2} (revisar)";
                revisar = true;
            }
            else
            {
                textoIgv = $"{simboloMoneda} {igv:N2}";
            }
        }
        else if (igv < 0m)
        {
            textoIgv = $"{simboloMoneda} {igv:N2} (revisar)";
            revisar = true;
        }
        else
        {
            textoIgv = esRxH ? "No aplica" : "No registrado";
        }

        return (textoSub, textoIgv, revisar);
    }

    private static List<ResumenMonedaPdf> ConstruirResumenesFinancieros(
        RendicionDetalleInfo detalle,
        IReadOnlyList<Gasto> gastosOrdenados)
    {
        var resumenes = new List<ResumenMonedaPdf>();
        if (gastosOrdenados.Count == 0)
        {
            string mon = NormalizarMoneda(detalle.Rendicion.Moneda);
            resumenes.Add(new ResumenMonedaPdf(
                mon,
                EtiquetaMoneda(mon),
                SimboloMoneda(mon),
                0,
                0m,
                "No registrado",
                "No registrado",
                null));
            return resumenes;
        }

        var porMoneda = gastosOrdenados
            .GroupBy(g => NormalizarMoneda(g.Moneda), StringComparer.Ordinal)
            .OrderBy(g => g.Key == "PEN" ? 0 : 1);

        foreach (var grupo in porMoneda)
        {
            string mon = grupo.Key;
            string simb = SimboloMoneda(mon);
            var lista = grupo.ToList();
            decimal totalReal = lista.Sum(g => g.Monto);

            int conSubtotal = 0;
            decimal sumaSubtotal = 0m;
            int gravadosTotal = 0;
            int gravadosConIgv = 0;
            decimal sumaIgv = 0m;
            int cantidadRxh = 0;

            foreach (var g in lista)
            {
                var comp = g.Comprobante;
                bool esRxH = comp is not null && EsReciboPorHonorarios(comp.TipoComprobante);
                if (esRxH)
                    cantidadRxh++;
                else
                    gravadosTotal++;

                if (comp is not null && comp.Subtotal > 0m)
                {
                    conSubtotal++;
                    sumaSubtotal += comp.Subtotal;
                }

                if (!esRxH && comp is not null && comp.Igv > 0m)
                {
                    gravadosConIgv++;
                    sumaIgv += comp.Igv;
                }
            }

            string textoSubResumen;
            if (conSubtotal == 0)
                textoSubResumen = "No registrado en los comprobantes";
            else if (conSubtotal == lista.Count)
                textoSubResumen = $"{simb} {sumaSubtotal:N2} ({conSubtotal} de {lista.Count} gastos)";
            else
                textoSubResumen = $"{simb} {sumaSubtotal:N2} (parcial: {conSubtotal} de {lista.Count} gastos; {lista.Count - conSubtotal} sin subtotal registrado)";

            string textoIgvResumen;
            if (gravadosTotal == 0 && cantidadRxh > 0)
                textoIgvResumen = "No aplica (Recibos por Honorarios)";
            else if (gravadosConIgv == 0)
                textoIgvResumen = cantidadRxh > 0
                    ? $"No registrado en comprobantes gravados ({cantidadRxh} Recibo(s) por Honorarios: No aplica)"
                    : "No registrado en los comprobantes";
            else if (gravadosConIgv == gravadosTotal)
                textoIgvResumen = cantidadRxh > 0
                    ? $"{simb} {sumaIgv:N2} ({gravadosConIgv}/{gravadosTotal} gravados; {cantidadRxh} RxH: No aplica)"
                    : $"{simb} {sumaIgv:N2} ({gravadosConIgv} de {gravadosTotal} comprobantes)";
            else
                textoIgvResumen = $"{simb} {sumaIgv:N2} (parcial: {gravadosConIgv} de {gravadosTotal} comprobantes gravados; {gravadosTotal - gravadosConIgv} sin IGV registrado)";

            string? nota = (conSubtotal < lista.Count || gravadosConIgv < gravadosTotal)
                ? "Los importes tributarios corresponden a la información registrada de los comprobantes. Los datos no disponibles se identifican expresamente."
                : null;

            resumenes.Add(new ResumenMonedaPdf(
                mon,
                EtiquetaMoneda(mon),
                simb,
                lista.Count,
                totalReal,
                textoSubResumen,
                textoIgvResumen,
                nota));
        }

        return resumenes;
    }

    public static string ConstruirCodigoRendicion(string rendicionId)
    {
        string limpio = (rendicionId ?? string.Empty).Trim();
        string corto = limpio.Length > 8 ? limpio[..8].ToUpperInvariant() : limpio.ToUpperInvariant();
        var sb = new StringBuilder("RND-");
        foreach (char c in corto)
        {
            if (char.IsAsciiLetterOrDigit(c))
                sb.Append(c);
        }
        return sb.Length > 4 ? sb.ToString() : "RND-0000";
    }

    public static string ConstruirNombreArchivoSeguro(string codigoRendicion, DateTime fechaGeneracion)
    {
        var sb = new StringBuilder();
        foreach (char c in (codigoRendicion ?? string.Empty))
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')
                sb.Append(c);
        }

        string codigoLimpio = sb.Length > 0 ? sb.ToString() : "RND";
        return $"Rendicion_{codigoLimpio}_{fechaGeneracion:yyyyMMdd_HHmmss}.pdf";
    }

    private static string SanitizarNombrePdf(string? nombre)
    {
        string baseName = Path.GetFileNameWithoutExtension(nombre ?? string.Empty);
        var sb = new StringBuilder();
        foreach (char c in baseName)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')
                sb.Append(c);
        }

        if (sb.Length == 0)
            sb.Append($"Rendicion_{DateTime.Now:yyyyMMdd_HHmmss}");

        return sb + ".pdf";
    }

    private static string NormalizarMoneda(string? moneda)
    {
        var limpio = moneda?.Trim().ToUpperInvariant() ?? string.Empty;
        if (limpio is "USD" or "$" or "US$" or "DOLARES" or "DÓLARES")
            return "USD";
        return "PEN";
    }

    private static string SimboloMoneda(string moneda) =>
        string.Equals(moneda, "USD", StringComparison.OrdinalIgnoreCase) ? "$" : "S/";

    private static string EtiquetaMoneda(string moneda) =>
        string.Equals(moneda, "USD", StringComparison.OrdinalIgnoreCase) ? "USD · Dólares ($)" : "PEN · Soles (S/)";

    public sealed record ClasificacionDocumentalPdf(
        TipoDocumentoPdf TipoDocumento,
        string TituloDocumento,
        string? SubtituloIdentificacion,
        string EtiquetaEstadoVisible,
        string NotaDocumental,
        string EncabezadoRecurrente);

    /// <summary>
    /// Determina la clasificación documental honesta del PDF según el estado local persistido.
    /// En v1.0 (sin Web Admin ni evidencia administrativa verificable persistida en el modelo),
    /// un valor local Estado = "Aprobada" nunca autoriza emitir un documento definitivo.
    /// </summary>
    public static ClasificacionDocumentalPdf ResolverClasificacionDocumental(string? estadoCrudo)
    {
        string limpio = estadoCrudo?.Trim() ?? string.Empty;

        if (string.Equals(limpio, "Borrador", StringComparison.OrdinalIgnoreCase))
        {
            return new ClasificacionDocumentalPdf(
                TipoDocumento: TipoDocumentoPdf.Preliminar,
                TituloDocumento: "INFORME PRELIMINAR DE RENDICIÓN DE GASTOS",
                SubtituloIdentificacion: "BORRADOR — DOCUMENTO PRELIMINAR",
                EtiquetaEstadoVisible: "Borrador",
                NotaDocumental: "BORRADOR — DOCUMENTO PRELIMINAR. Documento generado localmente por el trabajador; no implica presentación, transmisión ni aprobación administrativa.",
                EncabezadoRecurrente: "BORRADOR PRELIMINAR");
        }

        if (string.Equals(limpio, "Enviada", StringComparison.OrdinalIgnoreCase))
        {
            return new ClasificacionDocumentalPdf(
                TipoDocumento: TipoDocumentoPdf.Preliminar,
                TituloDocumento: "INFORME PRELIMINAR DE RENDICIÓN DE GASTOS",
                SubtituloIdentificacion: null,
                EtiquetaEstadoVisible: "Pendiente de envío",
                NotaDocumental: "Documento generado por el trabajador. Pendiente de envío y aprobación administrativa.",
                EncabezadoRecurrente: "INFORME PRELIMINAR");
        }

        if (string.Equals(limpio, "En revisión", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(limpio, "En revision", StringComparison.OrdinalIgnoreCase))
        {
            return new ClasificacionDocumentalPdf(
                TipoDocumento: TipoDocumentoPdf.Preliminar,
                TituloDocumento: "INFORME PRELIMINAR DE RENDICIÓN DE GASTOS",
                SubtituloIdentificacion: "DOCUMENTO PRELIMINAR — PENDIENTE DE APROBACIÓN",
                EtiquetaEstadoVisible: "En revisión (registro local)",
                NotaDocumental: "Documento preliminar generado por el trabajador. Pendiente de aprobación administrativa verificable.",
                EncabezadoRecurrente: "INFORME PRELIMINAR");
        }

        if (string.Equals(limpio, "Aprobada", StringComparison.OrdinalIgnoreCase))
        {
            // Sin evidencia administrativa verificable (responsable autorizado, fecha, ID y correspondencia de versión),
            // nunca se emite "INFORME DE RENDICIÓN DE GASTOS APROBADA".
            return new ClasificacionDocumentalPdf(
                TipoDocumento: TipoDocumentoPdf.Preliminar,
                TituloDocumento: "INFORME PRELIMINAR DE RENDICIÓN DE GASTOS",
                SubtituloIdentificacion: "COPIA PRELIMINAR — SIN VALIDACIÓN ADMINISTRATIVA",
                EtiquetaEstadoVisible: "Aprobada (registro local)",
                NotaDocumental: "Copia preliminar. Estado local registrado: Aprobada, sin evidencia administrativa verificable en este dispositivo. El documento definitivo requiere validación administrativa.",
                EncabezadoRecurrente: "COPIA PRELIMINAR");
        }

        if (string.Equals(limpio, "Rechazada", StringComparison.OrdinalIgnoreCase))
        {
            return new ClasificacionDocumentalPdf(
                TipoDocumento: TipoDocumentoPdf.Preliminar,
                TituloDocumento: "INFORME PRELIMINAR DE RENDICIÓN DE GASTOS",
                SubtituloIdentificacion: "DOCUMENTO PRELIMINAR — RENDICIÓN RECHAZADA",
                EtiquetaEstadoVisible: "Rechazada",
                NotaDocumental: "Documento preliminar. Estado local registrado: Rechazada. No consta un motivo de rechazo administrativo autorizado en este dispositivo.",
                EncabezadoRecurrente: "INFORME PRELIMINAR");
        }

        string etiquetaDesconocida = string.IsNullOrWhiteSpace(limpio)
            ? "Estado no determinado"
            : $"Estado local: {limpio}";

        return new ClasificacionDocumentalPdf(
            TipoDocumento: TipoDocumentoPdf.Preliminar,
            TituloDocumento: "INFORME PRELIMINAR DE RENDICIÓN DE GASTOS",
            SubtituloIdentificacion: "DOCUMENTO PRELIMINAR",
            EtiquetaEstadoVisible: etiquetaDesconocida,
            NotaDocumental: "Documento preliminar. El estado local registrado no representa una aprobación administrativa verificada.",
            EncabezadoRecurrente: "INFORME PRELIMINAR");
    }

    /// <summary>
    /// Valida que un PDF generado corresponda a la rendición activa y a la configuración actual
    /// de inclusión de detalle de productos, impidiendo abrir, guardar o compartir por error un documento obsoleto.
    /// </summary>
    public static bool EsPdfVigenteParaConfiguracion(
        ResultadoGeneracionPdf? pdfGenerado,
        string? rendicionIdActual,
        string? pdfRendicionId,
        bool incluirDetalleProductosActual)
    {
        if (pdfGenerado is null ||
            !pdfGenerado.Exito ||
            string.IsNullOrWhiteSpace(pdfGenerado.RutaArchivoPdf))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(rendicionIdActual) ||
            !string.Equals(pdfRendicionId, rendicionIdActual, StringComparison.Ordinal))
        {
            return false;
        }

        return pdfGenerado.IncluyeDetalleProductos == incluirDetalleProductosActual;
    }

    private static bool EsReciboPorHonorarios(string? tipoComprobante)
    {
        return !string.IsNullOrWhiteSpace(tipoComprobante) &&
               (string.Equals(tipoComprobante.Trim(), "Recibo por Honorarios", StringComparison.OrdinalIgnoreCase) ||
                tipoComprobante.Contains("Honorarios", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // SEGURIDAD DE DIRECTORIOS, ATOMICIDAD Y LIMPIEZA
    // =========================================================================

    private bool TryPrepararDirectorioPdfUsuario(string uidSeguro, out string dirUsuarioCanon, out string mensajeError)
    {
        dirUsuarioCanon = string.Empty;
        mensajeError = string.Empty;

        var cache = _obtenerCacheDirectory();
        if (string.IsNullOrWhiteSpace(cache))
        {
            mensajeError = "No está disponible el directorio temporal de la aplicación.";
            return false;
        }

        try
        {
            var cacheCanon = Path.GetFullPath(cache).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Directory.CreateDirectory(cacheCanon);
            if (EsEnlaceOReparsePoint(new DirectoryInfo(cacheCanon)))
            {
                mensajeError = "El directorio temporal de la aplicación no es seguro.";
                return false;
            }

            var raizPdf = Path.Combine(cacheCanon, SubdirectorioPdfPrivado);
            Directory.CreateDirectory(raizPdf);
            if (EsEnlaceOReparsePoint(new DirectoryInfo(raizPdf)))
            {
                mensajeError = "El directorio temporal de PDF presenta una redirección no autorizada.";
                return false;
            }

            var dirUsuario = Path.Combine(raizPdf, uidSeguro);
            Directory.CreateDirectory(dirUsuario);
            if (EsEnlaceOReparsePoint(new DirectoryInfo(dirUsuario)))
            {
                mensajeError = "El directorio de PDF del usuario presenta una redirección no autorizada.";
                return false;
            }

            dirUsuarioCanon = Path.GetFullPath(dirUsuario).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return true;
        }
        catch
        {
            mensajeError = "No se pudo preparar el directorio temporal para generar el PDF.";
            return false;
        }
    }

    private bool TryValidarRutaPdfPrivadaUsuarioActual(string? rutaCruda, out string rutaCanon)
    {
        rutaCanon = string.Empty;
        if (string.IsNullOrWhiteSpace(rutaCruda))
            return false;

        if (!TryObtenerUidVigente(null, null, out var uidSeguro, out _))
            return false;

        var cache = _obtenerCacheDirectory();
        if (string.IsNullOrWhiteSpace(cache))
            return false;

        try
        {
            string dirUsuario = Path.GetFullPath(Path.Combine(cache, SubdirectorioPdfPrivado, uidSeguro))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string candidata = Path.GetFullPath(rutaCruda.Trim());
            string? padre = Path.GetDirectoryName(candidata)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var comp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            if (!string.Equals(padre, dirUsuario, comp))
                return false;

            if (!string.Equals(Path.GetExtension(candidata), ".pdf", StringComparison.OrdinalIgnoreCase))
                return false;

            var info = new FileInfo(candidata);
            if (!info.Exists || EsEnlaceOReparsePoint(info) || info.Length < 100)
                return false;

            rutaCanon = candidata;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ObtenerRutaUnicaSinSobrescribir(string directorio, string nombreArchivo)
    {
        string candidata = Path.Combine(directorio, nombreArchivo);
        if (!File.Exists(candidata))
            return candidata;

        string baseName = Path.GetFileNameWithoutExtension(nombreArchivo);
        string ext = Path.GetExtension(nombreArchivo);
        for (int i = 1; i <= 999; i++)
        {
            string alt = Path.Combine(directorio, $"{baseName}_{i}{ext}");
            if (!File.Exists(alt))
                return alt;
        }

        return Path.Combine(directorio, $"{baseName}_{Guid.NewGuid():N}{ext}");
    }

    private static void LimpiarPdfsTemporalesAntiguos(string dirUsuario)
    {
        try
        {
            DateTime limite = DateTime.UtcNow.AddHours(-24);
            foreach (var archivo in Directory.EnumerateFiles(dirUsuario, "*.pdf"))
            {
                var info = new FileInfo(archivo);
                if (info.Exists && !EsEnlaceOReparsePoint(info) && info.LastWriteTimeUtc < limite)
                {
                    try { File.Delete(archivo); } catch { }
                }
            }
        }
        catch
        {
            // Limpieza oportunista no crítica; no interrumpir archivos recién compartidos.
        }
    }

    private long? ConsultarEspacioLibreSeguro(string dir)
    {
        try
        {
            var disp = _obtenerEspacioLibreBytes(dir);
            return disp.HasValue && disp.Value >= 0 ? disp.Value : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool VerificarCabeceraPdfValida(string ruta)
    {
        try
        {
            using var fs = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 100)
                return false;
            var buf = new byte[5];
            return fs.Read(buf, 0, 5) == 5 &&
                   buf[0] == (byte)'%' &&
                   buf[1] == (byte)'P' &&
                   buf[2] == (byte)'D' &&
                   buf[3] == (byte)'F' &&
                   buf[4] == (byte)'-';
        }
        catch
        {
            return false;
        }
    }

    private static void EliminarArchivoTemporalSeguro(string? rutaTemp)
    {
        if (string.IsNullOrWhiteSpace(rutaTemp))
            return;

        try
        {
            if (File.Exists(rutaTemp))
            {
                var info = new FileInfo(rutaTemp);
                if (!EsEnlaceOReparsePoint(info))
                    File.Delete(rutaTemp);
            }
        }
        catch
        {
            // Evitar propagar fallo de limpieza.
        }
    }

    private static bool EsEnlaceOReparsePoint(FileSystemInfo info)
    {
        try
        {
            if (!info.Exists)
                return true;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                return true;
            if (!string.IsNullOrEmpty(info.LinkTarget))
                return true;
            return info.ResolveLinkTarget(returnFinalTarget: true) is not null;
        }
        catch
        {
            return true;
        }
    }

    private static bool EsErrorEspacioInsuficiente(IOException ex)
    {
        const int ErrorHandleDiskFull = unchecked((int)0x80070027);
        const int ErrorDiskFull = unchecked((int)0x80070070);
        const int PosixEnospc = 28;
        int hr = ex.HResult;
        if (hr == ErrorHandleDiskFull || hr == ErrorDiskFull)
            return true;
        return !OperatingSystem.IsWindows() && (hr == PosixEnospc || (hr & 0xFFFF) == PosixEnospc);
    }

    private static ResultadoGeneracionPdf FalloGeneracion(string mensaje) =>
        new(false, null, null, 0, 0, false, 0, 0, 0, mensaje, Cancelado: false);

    private static ResultadoGeneracionPdf CanceladoPorSesion() =>
        new(false, null, null, 0, 0, false, 0, 0, 0, "La sesión cambió o expiró durante la generación del PDF.", Cancelado: true);
}
