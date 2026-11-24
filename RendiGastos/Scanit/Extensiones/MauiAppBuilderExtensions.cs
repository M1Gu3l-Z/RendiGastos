using Microsoft.Extensions.DependencyInjection.Extensions;
using RendiGastos.Scanit.Configuracion;
using RendiGastos.Scanit.Interfaces;
using RendiGastos.Scanit.Perfiles;
using RendiGastos.Scanit.Servicios;

namespace RendiGastos.Scanit.Extensiones;

/// <summary>
/// Métodos de extensión para registrar todos los servicios de <c>ocr</c>
/// en el contenedor de inyección de dependencias de .NET MAUI.
/// </summary>
public static class MauiAppBuilderExtensions
{
    /// <summary>
    /// Registra los servicios de escaneo de documentos, preprocesamiento de imágenes,
    /// reconocimiento óptico de caracteres (OCR), análisis de comprobantes (<see cref="IReceiptParser"/>)
    /// y repositorio local (<c>IReceiptRepository</c>) en el <see cref="MauiAppBuilder"/>.
    /// </summary>
    /// <param name="builder">Constructor de la aplicación .NET MAUI.</param>
    /// <param name="options">Acción opcional para configurar <see cref="OcrScannerOptions"/>.</param>
    /// <returns>El mismo <see cref="MauiAppBuilder"/> para encadenamiento fluido.</returns>
    public static MauiAppBuilder UseOcrScanner(
        this MauiAppBuilder builder,
        Action<OcrScannerOptions>? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddOcrScanner(options);
        return builder;
    }

    /// <summary>
    /// Registra los servicios de <c>ocr</c> directamente sobre una colección <see cref="IServiceCollection"/>
    /// (útil para pruebas unitarias o escenarios de hospedaje personalizados).
    /// </summary>
    /// <param name="services">Colección de servicios de DI.</param>
    /// <param name="configure">Acción opcional para configurar <see cref="OcrScannerOptions"/>.</param>
    /// <returns>La misma instancia de <see cref="IServiceCollection"/>.</returns>
    public static IServiceCollection AddOcrScanner(
        this IServiceCollection services,
        Action<OcrScannerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var scannerOptions = new OcrScannerOptions();
        configure?.Invoke(scannerOptions);

        services.AddSingleton(scannerOptions);

        // Perfil fiscal de Perú (SUNAT) incluido por defecto
        services.AddSingleton<ICountryReceiptProfile, PeruProfile>();

        foreach (var customProfile in scannerOptions.CustomProfiles)
        {
            services.AddSingleton(typeof(ICountryReceiptProfile), customProfile);
        }

        // Servicios principales del módulo ocr
        services.TryAddSingleton<IImagePreprocessor, ImagePreprocessorService>();
        services.TryAddSingleton<IDocumentScanner, DocumentScannerService>();
        services.TryAddSingleton<IOcrService, OcrService>();
        services.TryAddSingleton<ILayoutReconstructor, LayoutReconstructor>();
        services.TryAddSingleton<IOcrLayoutCache, OcrLayoutCache>();
        services.TryAddSingleton<IReceiptParser, ReceiptParserService>();

        return services;
    }
}
