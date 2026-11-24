namespace RendiGastos.Scanit.Modelos;

/// <summary>
/// Representa un cuadro delimitador (bounding box) de un elemento reconocido en la imagen.
/// </summary>
/// <param name="X">Coordenada X superior izquierda en píxeles o normalizada.</param>
/// <param name="Y">Coordenada Y superior izquierda en píxeles o normalizada.</param>
/// <param name="Width">Ancho del cuadro delimitador.</param>
/// <param name="Height">Alto del cuadro delimitador.</param>
public readonly record struct OcrBoundingBox(float X, float Y, float Width, float Height)
{
    /// <summary>
    /// Coordenada derecha (<c>X + Width</c>).
    /// </summary>
    public float Right => X + Width;

    /// <summary>
    /// Coordenada inferior (<c>Y + Height</c>).
    /// </summary>
    public float Bottom => Y + Height;
}

/// <summary>
/// Representa una palabra o elemento individual reconocido dentro de una línea de OCR.
/// </summary>
public sealed class OcrWord
{
    /// <summary>
    /// Texto de la palabra reconocida.
    /// </summary>
    public required string Text { get; init; }

    /// <summary>
    /// Nivel de confianza del reconocimiento entre <c>0.0</c> y <c>1.0</c>.
    /// </summary>
    public double Confidence { get; init; } = 1.0;

    /// <summary>
    /// Ubicación geométrica de la palabra en la imagen.
    /// </summary>
    public OcrBoundingBox BoundingBox { get; init; }
}

/// <summary>
/// Representa una línea individual de texto reconocida por el motor de OCR.
/// </summary>
public sealed class OcrLine
{
    /// <summary>
    /// Texto completo de la línea reconocida.
    /// </summary>
    public required string Text { get; init; }

    /// <summary>
    /// Nivel de confianza promedio de la línea entre <c>0.0</c> y <c>1.0</c>.
    /// </summary>
    public double Confidence { get; init; } = 1.0;

    /// <summary>
    /// Cuadro delimitador de la línea en la imagen.
    /// </summary>
    public OcrBoundingBox BoundingBox { get; init; }

    /// <summary>
    /// Palabras que conforman la línea.
    /// </summary>
    public IReadOnlyList<OcrWord> Words { get; init; } = [];
}

/// <summary>
/// Representa un bloque o párrafo de texto contiguo detectado por el motor de OCR.
/// </summary>
public sealed class OcrBlock
{
    /// <summary>
    /// Texto concatenado del bloque.
    /// </summary>
    public required string Text { get; init; }

    /// <summary>
    /// Nivel de confianza promedio del bloque entre <c>0.0</c> y <c>1.0</c>.
    /// </summary>
    public double Confidence { get; init; } = 1.0;

    /// <summary>
    /// Cuadro delimitador del bloque en la imagen.
    /// </summary>
    public OcrBoundingBox BoundingBox { get; init; }

    /// <summary>
    /// Líneas de texto contenidas dentro de este bloque.
    /// </summary>
    public IReadOnlyList<OcrLine> Lines { get; init; } = [];
}

/// <summary>
/// Resultado estructurado de la ejecución de reconocimiento óptico de caracteres (OCR).
/// </summary>
public sealed class OcrResult
{
    /// <summary>
    /// Indica si el proceso de OCR se completó con éxito.
    /// </summary>
    public bool IsSuccess { get; init; }

    /// <summary>
    /// Texto completo reconocido en el documento, separado por saltos de línea.
    /// </summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>
    /// Líneas individuales reconocidas, ordenadas verticalmente de arriba hacia abajo.
    /// </summary>
    public IReadOnlyList<OcrLine> Lines { get; init; } = [];

    /// <summary>
    /// Bloques de texto reconocidos en la imagen.
    /// </summary>
    public IReadOnlyList<OcrBlock> Blocks { get; init; } = [];

    /// <summary>
    /// Puntaje de confianza global del OCR entre <c>0.0</c> y <c>1.0</c>.
    /// </summary>
    public double Confidence { get; init; }

    /// <summary>
    /// Código de idioma utilizado o detectado durante el reconocimiento (ej. <c>es-ES</c>).
    /// </summary>
    public string Language { get; init; } = "es-ES";

    /// <summary>
    /// Nombre del motor nativo que procesó la imagen (ej. <c>Google ML Kit v2</c>, <c>Apple Vision</c>, <c>Windows.Media.Ocr</c>).
    /// </summary>
    public string EngineName { get; init; } = string.Empty;

    /// <summary>
    /// Tiempo empleado en el reconocimiento.
    /// </summary>
    public TimeSpan ProcessingTime { get; init; }

    /// <summary>
    /// Mensaje de error en caso de que <see cref="IsSuccess"/> sea <c>false</c>.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Crea una instancia exitosa de <see cref="OcrResult"/>.
    /// </summary>
    public static OcrResult Success(
        string text,
        IReadOnlyList<OcrLine> lines,
        IReadOnlyList<OcrBlock> blocks,
        double confidence,
        string engineName = "",
        string language = "es-ES",
        TimeSpan processingTime = default) => new()
    {
        IsSuccess = true,
        Text = text,
        Lines = lines,
        Blocks = blocks,
        Confidence = Math.Clamp(confidence, 0.0, 1.0),
        EngineName = engineName,
        Language = language,
        ProcessingTime = processingTime
    };

    /// <summary>
    /// Crea una instancia fallida de <see cref="OcrResult"/>.
    /// </summary>
    public static OcrResult Failure(string errorMessage, string engineName = "") => new()
    {
        IsSuccess = false,
        Text = string.Empty,
        Lines = [],
        Blocks = [],
        Confidence = 0.0,
        EngineName = engineName,
        ErrorMessage = errorMessage
    };
}
