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
    }

    public sealed class Service
    {
        public List<string> Ports { get; set; } = [];

        public string? Restart { get; set; }

        public Dictionary<string, string> Environment { get; set; } = [];
    }
}
