using Jellyfin.Plugin.Subsonic.Auth;
using Jellyfin.Plugin.Subsonic.Playback;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Subsonic;

/// <summary>Registers plugin services with Jellyfin's DI container.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<SubsonicAuth>();
        serviceCollection.AddHostedService<ResumeTracker>();
    }
}
