// Live TV registration adapted from BBC iPlayer Live TV by tescophil (GPL-3.0).
using System.Security.Cryptography;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RteLiveTv;

public sealed class LiveTvRegistration : IHostedService
{
    private readonly ITunerHostManager tuners;
    private readonly IListingsManager listings;
    private readonly IConfigurationManager configManager;
    private readonly IServerApplicationHost host;
    private readonly ITaskManager tasks;
    private readonly IHostApplicationLifetime lifetime;
    private readonly ILogger<LiveTvRegistration> log;

    public LiveTvRegistration(ITunerHostManager tuners, IListingsManager listings,
        IConfigurationManager configManager, IServerApplicationHost host, ITaskManager tasks,
        IHostApplicationLifetime lifetime, ILogger<LiveTvRegistration> log)
    {
        this.tuners = tuners;
        this.listings = listings;
        this.configManager = configManager;
        this.host = host;
        this.tasks = tasks;
        this.lifetime = lifetime;
        this.log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lifetime.ApplicationStarted.Register(() => _ = RegisterWithRetryAsync());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task RegisterWithRetryAsync()
    {
        for (var attempt = 0; attempt < 30 && !lifetime.ApplicationStopping.IsCancellationRequested; attempt++)
        {
            try
            {
                await RegisterAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                if (attempt == 29)
                {
                    log.LogError(ex, "RTÉ Live TV could not register its tuner and guide");
                    return;
                }
                log.LogDebug(ex, "RTÉ Live TV waiting for Jellyfin startup");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), lifetime.ApplicationStopping).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RegisterAsync()
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not ready");
        var config = plugin.Configuration;
        if (string.IsNullOrEmpty(config.FeedKey))
        {
            config.FeedKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            plugin.SaveConfiguration();
        }
        var root = host.GetApiUrlForLocalAccess(null, false).TrimEnd('/') + "/RteLiveTv";
        var playlistUrl = root + "/playlist.m3u?key=" + config.FeedKey;
        var guideUrl = root + "/guide.xml?key=" + config.FeedKey;
        var options = configManager.GetConfiguration<LiveTvOptions>("livetv");
        var tuner = options.TunerHosts.FirstOrDefault(t => t.Type == "m3u" && (t.Url ?? "").Contains("/RteLiveTv/", StringComparison.Ordinal));
        var created = tuner is null;
        if (tuner is null || tuner.Url != playlistUrl)
        {
            tuner ??= new TunerHostInfo { Type = "m3u", FriendlyName = "RTÉ (plugin)", AllowStreamSharing = true };
            tuner.Url = playlistUrl;
            tuner = await tuners.SaveTunerHost(tuner, false).ConfigureAwait(false);
        }
        var guide = options.ListingProviders.FirstOrDefault(p => p.Type == "xmltv" && (p.Path ?? "").Contains("/RteLiveTv/", StringComparison.Ordinal));
        if (guide is null || guide.Path != guideUrl || !guide.EnabledTuners.Contains(tuner.Id))
        {
            created |= guide is null;
            guide ??= new ListingsProviderInfo { Type = "xmltv", EnableAllTuners = false };
            guide.Path = guideUrl;
            guide.EnabledTuners = guide.EnabledTuners.Append(tuner.Id).Distinct().ToArray();
            guide = await listings.SaveListingProvider(guide, false, false).ConfigureAwait(false);
        }
        config.TunerId = tuner.Id;
        config.ListingsId = guide.Id;
        plugin.SaveConfiguration();
        if (created)
        {
            var task = tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "RefreshGuide");
            if (task is not null) tasks.QueueScheduledTask(task.ScheduledTask, new TaskOptions());
        }
        log.LogInformation("RTÉ Live TV tuner and guide registered");
    }
}
