using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Interfaces;

public interface ILayoutReconstructor
{
    string Reconstruct(OcrResult result, int columns = 100);
}
