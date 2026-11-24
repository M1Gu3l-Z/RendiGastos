namespace RendiGastos.Scanit.Modelos;

/// <summary>
/// Representa el resultado tipado de una operación asíncrona o síncrona,
/// evitando propagar excepciones no controladas hacia la capa de presentación (UI).
/// </summary>
/// <typeparam name="T">Tipo del valor devuelto cuando la operación es exitosa.</typeparam>
public sealed class OperationResult<T>
{
    /// <summary>
    /// Indica si la operación concluyó exitosamente.
    /// </summary>
    public bool IsSuccess { get; init; }

    /// <summary>
    /// Indica si la operación fue cancelada por el usuario o mediante un <see cref="CancellationToken"/>.
    /// </summary>
    public bool IsCancelled { get; init; }

    /// <summary>
    /// Valor resultante de la operación cuando <see cref="IsSuccess"/> es <c>true</c>.
    /// </summary>
    public T? Value { get; init; }

    /// <summary>
    /// Mensaje descriptivo del error cuando <see cref="IsSuccess"/> es <c>false</c>.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Código opcional de error (ej. <c>PERMISSION_DENIED</c>, <c>OCR_FAILED</c>).
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Excepción capturada internamente para diagnóstico, si aplica.
    /// </summary>
    public Exception? Exception { get; init; }

    /// <summary>
    /// Crea un resultado exitoso con el valor especificado.
    /// </summary>
    /// <param name="value">Valor producido por la operación.</param>
    /// <returns>Instancia exitosa de <see cref="OperationResult{T}"/>.</returns>
    public static OperationResult<T> Success(T value) => new()
    {
        IsSuccess = true,
        Value = value
    };

    /// <summary>
    /// Crea un resultado fallido con un mensaje descriptivo y detalles opcionales.
    /// </summary>
    /// <param name="errorMessage">Mensaje legible para el usuario o registro.</param>
    /// <param name="errorCode">Código identificador del error.</param>
    /// <param name="exception">Excepción original capturada.</param>
    /// <returns>Instancia fallida de <see cref="OperationResult{T}"/>.</returns>
    public static OperationResult<T> Failure(string errorMessage, string? errorCode = null, Exception? exception = null) => new()
    {
        IsSuccess = false,
        ErrorMessage = errorMessage,
        ErrorCode = errorCode,
        Exception = exception
    };

    /// <summary>
    /// Crea un resultado que indica que la operación fue cancelada.
    /// </summary>
    /// <param name="message">Mensaje opcional de cancelación.</param>
    /// <returns>Instancia cancelada de <see cref="OperationResult{T}"/>.</returns>
    public static OperationResult<T> Cancelled(string? message = "La operación fue cancelada.") => new()
    {
        IsSuccess = false,
        IsCancelled = true,
        ErrorMessage = message,
        ErrorCode = "CANCELLED"
    };
}
