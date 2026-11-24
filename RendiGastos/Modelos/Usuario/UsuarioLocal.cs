using SQLite;

namespace RendiGastos.Modelos.Usuario;

[Table("usuarios_locales")]
public class UsuarioLocal
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    [Indexed]
    public string Uid { get; set; } = string.Empty;

    public string Correo { get; set; } = string.Empty;
    public string NombreCompleto { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public DateTime FechaExpiracionToken { get; set; }
    public bool SesionIniciada { get; set; }
}