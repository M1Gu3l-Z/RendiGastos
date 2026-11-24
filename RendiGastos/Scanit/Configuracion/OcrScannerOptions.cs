using RendiGastos.Scanit.Interfaces;
using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Configuracion;

/// <summary>
/// Opciones de configuración general para el módulo <c>ocr</c> registradas mediante <c>UseOcrScanner</c>.
/// </summary>
public sealed class OcrScannerOptions
{
    /// <summary>
    /// Código ISO 3166-1 alfa-2 del perfil de país activo por defecto (ej. <c>PE</c> para Perú, <c>CL</c> para Chile).
    /// Por defecto es <c>PE</c>.
    /// </summary>
    public string DefaultCountryCode { get; set; } = "PE";

    /// <summary>
    /// Idioma preferido para el reconocimiento óptico de caracteres y corrección lingüística (por defecto <c>es-ES</c>).
    /// </summary>
    public string PreferredLanguage { get; set; } = "es-ES";

    /// <summary>
    /// Umbral mínimo de confianza (<c>0.0</c> a <c>1.0</c>) por debajo del cual un campo extraído
    /// se marca automáticamente en <see cref="ReceiptData.DoubtfulFields"/> para revisión manual.
    /// Por defecto <c>0.75</c>.
    /// </summary>
    public double ConfidenceThreshold { get; set; } = 0.75;

    /// <summary>
    /// Nombre del archivo de base de datos SQLite local donde se almacenan los comprobantes.
    /// Por defecto <c>scanit_receipts.db3</c>.
    /// </summary>
    public string DatabaseFileName { get; set; } = "scanit_receipts.db3";

    /// <summary>
    /// Ruta absoluta personalizada para la base de datos SQLite. Si es <c>null</c>, se utiliza
    /// el directorio de datos de la aplicación combinado con <see cref="DatabaseFileName"/>.
    /// </summary>
    public string? CustomDatabasePath { get; set; }

    /// <summary>
    /// Opciones predeterminadas de preprocesamiento de imágenes antes de ejecutar el OCR.
    /// </summary>
    public ImagePreprocessingOptions Preprocessing { get; set; } = new();

    /// <summary>
    /// Lista de perfiles de país adicionales personalizados registrados al configurar el módulo.
    /// </summary>
    public List<ICountryReceiptProfile> CustomProfiles { get; } = [];

    /// <summary>
    /// Agrega un perfil de país adicional a la configuración.
    /// </summary>
    /// <param name="profile">Perfil de país a registrar.</param>
    /// <returns>La misma instancia de <see cref="OcrScannerOptions"/> para encadenamiento fluido.</returns>
    public OcrScannerOptions AddCountryProfile(ICountryReceiptProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        CustomProfiles.Add(profile);
        return this;
    }
}
