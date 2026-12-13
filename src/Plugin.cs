using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.NextcloudBackup;

public sealed class Configuration : BasePluginConfiguration { }

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer xml)
    : BasePlugin<Configuration>(paths, xml), IHasWebPages
{
    public override Guid Id => new("e6dfa5b2-7f01-46fd-9ac7-cfdbb3853eb6");
    public override string Name => "Sauvegarde Nextcloud";
    public override string Description => "Envoi vérifié des sauvegardes Jellyfin vers Nextcloud.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "nextcloudBackup",
            EmbeddedResourcePath = "Jellyfin.Plugin.NextcloudBackup.dashboard.html",
            EnableInMainMenu = true,
            MenuSection = "server",
            MenuIcon = "cloud_upload",
            DisplayName = Name
        };
    }
}
