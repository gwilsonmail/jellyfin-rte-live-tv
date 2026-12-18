using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RteLiveTv;

[ApiController]
[AllowAnonymous]
[Route("RteLiveTv")]
public sealed class RteLiveTvController : ControllerBase
{
    private readonly RteClient rte;
    private readonly IMediaEncoder encoder;
    private readonly ILogger<RteLiveTvController> log;

    public RteLiveTvController(RteClient rte, IMediaEncoder encoder, ILogger<RteLiveTvController> log)
    {
        this.rte = rte;
        this.encoder = encoder;
        this.log = log;
    }

    private static bool Authorized(string? key)
    {
        var expected = Plugin.Instance?.Configuration.FeedKey;
        return !string.IsNullOrEmpty(expected) && key is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(key));
    }

    [HttpGet("playlist.m3u")]
    public IActionResult Playlist([FromQuery] string? key)
    {
        if (!Authorized(key)) return NotFound();
        var root = $"{Request.Scheme}://{Request.Host}{Request.PathBase}/RteLiveTv";
        var b = new StringBuilder("#EXTM3U\n");
        foreach (var c in RteClient.Channels)
        {
            b.AppendLine($"#EXTINF:-1 tvg-id=\"{c.Id}\" tvg-name=\"{c.Name}\" group-title=\"RTÉ\",{c.Name}");
            b.AppendLine($"{root}/live/{c.Id}.ts?key={key}");
        }
        return Content(b.ToString(), "audio/x-mpegurl", Encoding.UTF8);
    }

    [HttpGet("guide.xml")]
    public async Task<IActionResult> Guide([FromQuery] string? key, CancellationToken ct)
    {
        if (!Authorized(key)) return NotFound();
        try
        {
            var programmes = await rte.GetScheduleAsync(ct).ConfigureAwait(false);
            var output = new StringBuilder();
            using (var writer = XmlWriter.Create(output, new XmlWriterSettings { OmitXmlDeclaration = true }))
            {
                writer.WriteStartElement("tv");
                writer.WriteAttributeString("generator-info-name", "Jellyfin RTÉ Live TV");
                foreach (var channel in RteClient.Channels)
                {
                    writer.WriteStartElement("channel");
                    writer.WriteAttributeString("id", channel.Id);
                    writer.WriteElementString("display-name", channel.Name);
                    writer.WriteEndElement();
                }
                foreach (var p in programmes)
                {
                    writer.WriteStartElement("programme");
                    writer.WriteAttributeString("channel", p.ChannelId);
                    writer.WriteAttributeString("start", Time(p.Start));
                    writer.WriteAttributeString("stop", Time(p.End));
                    writer.WriteElementString("title", p.Title);
                    if (!string.IsNullOrWhiteSpace(p.Description)) writer.WriteElementString("desc", p.Description);
                    if (Uri.TryCreate(p.Image, UriKind.Absolute, out var image) && image.Scheme == "https")
                    {
                        writer.WriteStartElement("icon");
                        writer.WriteAttributeString("src", image.ToString());
                        writer.WriteEndElement();
                    }
                    writer.WriteEndElement();
                }
                writer.WriteEndElement();
            }
            return Content(output.ToString(), "application/xml", Encoding.UTF8);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("RTÉ guide unavailable ({Error})", ex.GetType().Name);
            return StatusCode(502, "RTÉ guide unavailable. Check the server log and Ireland proxy.");
        }
    }

    [HttpGet("live/{id}.ts")]
    public async Task<IActionResult> Live([FromRoute] string id, [FromQuery] string? key, CancellationToken ct)
    {
        if (!Authorized(key) || !RteClient.Channels.Any(c => c.Id == id)) return NotFound();
        Uri stream;
        try
        {
            stream = await rte.GetLiveStreamAsync(id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var detail = ex is InvalidOperationException ? ex.Message
                : ex is HttpRequestException http ? $"HTTP {(int?)http.StatusCode}" : ex.GetType().Name;
            log.LogWarning("RTÉ playback unavailable for {Channel}: {Reason}", id, detail);
            return StatusCode(502, "RTÉ did not provide a playable unencrypted live stream. Check the plugin documentation.");
        }
        if (string.IsNullOrWhiteSpace(encoder.EncoderPath) || !System.IO.File.Exists(encoder.EncoderPath))
            return StatusCode(503, "Jellyfin ffmpeg is unavailable.");

        var start = new ProcessStartInfo
        {
            FileName = encoder.EncoderPath, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var arg in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-i", stream.ToString(),
            "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-f", "mpegts", "pipe:1" })
            start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            var buffer = new byte[188 * 512];
            var count = await process.StandardOutput.BaseStream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (count == 0)
            {
                log.LogWarning("RTÉ ffmpeg produced no data for {Channel}", id);
                return StatusCode(502, "RTÉ stream could not be read by ffmpeg.");
            }
            Response.ContentType = "video/mp2t";
            Response.Headers.CacheControl = "no-store";
            await Response.Body.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                await Response.Body.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            _ = errors;
            return new EmptyResult();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return new EmptyResult();
        }
        finally
        {
            try { if (process.Id > 0 && !process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) { }
        }
    }

    private static string Time(DateTimeOffset time)
        => time.UtcDateTime.ToString("yyyyMMddHHmmss +0000", CultureInfo.InvariantCulture);
}
