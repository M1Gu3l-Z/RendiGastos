using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Interfaces;

public interface IOcrLayoutCache
{
    void Set(OcrResult result);

    bool TryGet(out OcrResult result);

    void Clear();

    bool TrySetIfSessionCurrent(OcrResult result, long expectedSessionGeneration);

    bool TrySetIfSessionCurrent(OcrResult result, long expectedSessionGeneration, string expectedUid);
}
