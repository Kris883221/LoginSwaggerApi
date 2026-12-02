using System.Net;
using System.Net.Mail;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Notificaciones.Api.Data;
using Notificaciones.Api.Models;

namespace Notificaciones.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class NotificacionesController : ControllerBase
{
    private readonly NotificacionesDbContext _context;
    private readonly IConfiguration _config;

    public NotificacionesController(NotificacionesDbContext context, IConfiguration config)
    {
        _context = context;
        _config = config;
    }

    private bool EsLlamadaAutorizada()
    {
        var apiKeyEsperada = _config["InternalAuth:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKeyEsperada)) return false;

        return Request.Headers.TryGetValue("X-Internal-Api-Key", out var apiKeyRecibida)
               && apiKeyRecibida == apiKeyEsperada;
    }

    [HttpPost("enviar")]
    public async Task<IActionResult> EnviarCorreo([FromBody] EnviarCorreoRequest request)
    {
        if (!EsLlamadaAutorizada())
            return Unauthorized(new { mensaje = "Acceso denegado. Se requiere credencial de servicio válida." });

        var registro = new EnvioCorreo
        {
            UsuarioId = request.UsuarioId,
            Destinatario = request.Destinatario,
            Tipo = request.Tipo,
            Asunto = request.Asunto,
            FechaEnvioUtc = DateTime.UtcNow
        };

        try
        {
            var host = _config["Email:SmtpHost"]!;
            var port = int.Parse(_config["Email:SmtpPort"]!);
            var remitente = _config["Email:Remitente"]!;
            var password = _config["Email:Password"]!;

            using var cliente = new SmtpClient(host, port)
            {
                UseDefaultCredentials = false,
                Credentials = new NetworkCredential(remitente, password),
                EnableSsl = true
            };

            var mensaje = new MailMessage
            {
                From = new MailAddress(remitente, "Sistema Seguridad Distribuida"),
                Subject = request.Asunto,
                Body = request.CuerpoHtml,
                IsBodyHtml = true
            };
            mensaje.To.Add(request.Destinatario);

            await cliente.SendMailAsync(mensaje);

            registro.Estado = "Enviado";
            _context.EnviosCorreo.Add(registro);
            await _context.SaveChangesAsync();

            return Ok(new { mensaje = "Correo enviado y registrado.", envioId = registro.Id });
        }
        catch (Exception ex)
        {
            registro.Estado = "Error";
            registro.DetalleError = ex.InnerException?.Message ?? ex.Message;
            _context.EnviosCorreo.Add(registro);
            await _context.SaveChangesAsync();

            return StatusCode(500, new { mensaje = "Error al enviar el correo." });
        }
    }

    [HttpGet("historial")]
    public async Task<IActionResult> Historial()
    {
        if (!EsLlamadaAutorizada())
            return Unauthorized(new { mensaje = "Acceso denegado." });

        var historial = await _context.EnviosCorreo
            .OrderByDescending(e => e.FechaEnvioUtc)
            .Take(50)
            .ToListAsync();

        return Ok(historial);
    }
}

public record EnviarCorreoRequest(int? UsuarioId, string Destinatario, string Tipo, string Asunto, string CuerpoHtml);