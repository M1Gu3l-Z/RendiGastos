using RendiGastos.Scanit.Interfaces;
using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Servicios;

public sealed class OcrLayoutCache : IOcrLayoutCache
{
    private readonly object _sync = new();
    private OcrResult? _lastResult;

    public void Set(OcrResult result)
    {
        if (result is null)
        {
            return;
        }

        lock (_sync)
        {
            _lastResult = result;
        }
    }

    public bool TryGet(out OcrResult result)
    {
        lock (_sync)
        {
            result = _lastResult!;
            return result is not null;
        }
    }
}
