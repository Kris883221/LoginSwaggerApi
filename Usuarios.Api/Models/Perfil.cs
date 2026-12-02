namespace Usuarios.Api.Models;

public class Perfil
{
    public int Id { get; set; }
    public int UsuarioId { get; set; } // Identificador compartido con AuthDB (sin FK entre BDs)
    public string Nombre { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Telefono { get; set; }
    public string? Direccion { get; set; }
    public DateTime FechaCreacionUtc { get; set; } = DateTime.UtcNow;
    public DateTime? FechaActualizacionUtc { get; set; }
}