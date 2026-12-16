using System.Security.Cryptography;
using System.Text;
using Blocks.Genesis;
using Microsoft.Extensions.Configuration;

namespace Devops.DomainService.Deployment.Services
{
    /// <summary>
    /// The shared secret the Worker sends to the API's internal broadcast endpoint.
    /// <para>
    /// <c>InternalHubSecret</c> wins when configured. Otherwise the value is derived from the
    /// database connection string, which only the API and the Worker hold. It used to fall back to
    /// <c>RootTenantId</c>, which is public (it is the <c>x-blocks-key</c> in every frontend bundle),
    /// so anyone could broadcast to connected clients.
    /// </para>
    /// </summary>
    public static class DeploymentHubSecret
    {
        public const string HeaderName = "X-Internal-Secret";
        public const string ConfigurationKey = "InternalHubSecret";

        private const string DerivationLabel = "blocks-release/deployment-hub-broadcast/v1";

        /// <summary>The secret to send or expect, or null when neither source is available.</summary>
        public static string? Resolve(IConfiguration configuration, IBlocksSecret? blocksSecret)
        {
            var configured = configuration[ConfigurationKey];
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return configured;
            }

            var serverOnly = blocksSecret?.DatabaseConnectionString;
            if (string.IsNullOrWhiteSpace(serverOnly))
            {
                return null;
            }

            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(serverOnly));
            return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(DerivationLabel)));
        }

        /// <summary>Constant-time comparison; false when either side is empty.</summary>
        public static bool Matches(string? provided, string? expected)
        {
            if (string.IsNullOrWhiteSpace(provided) || string.IsNullOrWhiteSpace(expected))
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(provided),
                Encoding.UTF8.GetBytes(expected));
        }
    }
}
