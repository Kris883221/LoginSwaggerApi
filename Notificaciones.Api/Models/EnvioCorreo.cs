namespace Notificaciones.Api.Models;

public class EnvioCorreo
{
    public int Id { get; set; }
    public int? UsuarioId { get; set; }
    public string Destinatario { get; set; } = string.Empty;
    public string Tipo { get; set; } = string.Empty; // "Bienvenida" o "Recuperacion"
    public string Asunto { get; set; } = string.Empty;
    public string Estado { get; set; } = string.Empty; // "Enviado" o "Error"
    public string? DetalleError { get; set; }
    public DateTime FechaEnvioUtc { get; set; } = DateTime.UtcNow;
}