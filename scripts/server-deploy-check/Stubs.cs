// Stand-ins for the few Aspire types the generated StratumDeploy and StratumServer use.
#nullable enable

public interface IDistributedApplicationBuilder
{
    string AppHostDirectory { get; }

    Microsoft.Extensions.Configuration.IConfiguration Configuration { get; }
}

namespace Microsoft.Extensions.Configuration
{
    public interface IConfiguration
    {
        string? this[string key] { get; }
    }
}

namespace Aspire.Hosting.Docker.Resources
{
    public sealed class ComposeFile
    {
        public Dictionary<string, Service> Services { get; set; } = [];

        public Dictionary<string, ServiceNodes.Volume> Volumes { get; set; } = [];

        public ComposeFile AddVolume(ServiceNodes.Volume volume)
        {
            Volumes[volume.Name] = volume;
            return this;
        }
    }

    public sealed class Service
    {
        public List<string> Ports { get; set; } = [];

        public string? Restart { get; set; }

        public Dictionary<string, string> Environment { get; set; } = [];

        public List<ServiceNodes.Volume> Volumes { get; set; } = [];

        public Service AddVolume(ServiceNodes.Volume volume)
        {
            Volumes.Add(volume);
            return this;
        }
    }
}

namespace Aspire.Hosting.Docker.Resources.ServiceNodes
{
    public sealed class Volume
    {
        public required string Name { get; set; }

        public string? Type { get; set; }

        public string? Source { get; set; }

        public string? Target { get; set; }

        public string? Driver { get; set; }

        public bool? ReadOnly { get; set; }
    }
}
