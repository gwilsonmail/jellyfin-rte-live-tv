using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.RteLiveTv;

public sealed class PluginConfiguration : BasePluginConfiguration
{
    public string FeedKey { get; set; } = "";
    public string TunerId { get; set; } = "";
    public string ListingsId { get; set; } = "";
}

public sealed class Plugin : BasePlugin<PluginConfiguration>
{
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }
    public override string Name => "RTÉ Live TV";
    public override Guid Id => Guid.Parse("613275a8-a917-47cb-95f2-14927c57fd0a");
    public override string Description => "RTÉ live channels and programme guide for Jellyfin.";
}

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<RteClient>();
        services.AddHostedService<LiveTvRegistration>();
    }
}
