using System.Xml.Linq;
using Amazon.ElasticLoadBalancingV2;
using FlociLab.Core.Endpoints;

namespace FlociLab.Aws.ElbV2;

/// <summary>
/// The whole of the emulator-specific wiring for this sample — AWS is the easy provider
/// (docs/BLAZOR-PLAN.md §7). <see cref="FlociAwsExtensions.ForFloci"/> sets the three knobs every
/// <c>Amazon*Config</c> shares; Elastic Load Balancing v2 needs none of its own. It is a Query-protocol
/// service — every call is a form-encoded POST to the base endpoint with an <c>Action</c> field —
/// so nothing else about the SDK usage differs from production.
/// </summary>
public sealed class ElbV2ClientFactory(AwsEndpoints endpoints)
{
    /// <summary>Base URL, for showing the wire-level request alongside the SDK call.</summary>
    public string ServiceUrl => endpoints.ServiceUrl.TrimEnd('/');

    /// <summary>
    /// A VPC and two subnets in different Availability Zones. A load balancer cannot be made without
    /// subnets, and listing them takes EC2's SDK package — a second cloud dependency
    /// (docs/BLAZOR-PLAN.md §3, constraint 1). floci 2.6.0 stopped using deterministic ids
    /// (<c>subnet-default-us-east-1-a</c>) for its default VPC, so against the emulator the sample
    /// asks EC2's wire API directly: one form-encoded <c>DescribeSubnets</c> POST, no SDK. Against
    /// real AWS there is nothing to discover from here, so the placeholder ids below are returned
    /// and the first step that needs them fails with the AWS error, which is the honest outcome:
    /// substitute your own VPC and two subnets in different Availability Zones there.
    /// </summary>
    public async Task<ElbNetwork> FindNetworkAsync(CancellationToken ct)
    {
        if (!endpoints.UseEmulator)
        {
            return new ElbNetwork("vpc-REPLACE-ME", ["subnet-REPLACE-ME-a", "subnet-REPLACE-ME-b"]);
        }

        using HttpClient http = new();
        using HttpRequestMessage request = new(HttpMethod.Post, $"{this.ServiceUrl}/")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["Action"] = "DescribeSubnets", ["Version"] = "2016-11-15" }),
        };

        // floci routes a Query-protocol call by the service named in the credential scope; it does
        // not check the signature.
        request.Headers.TryAddWithoutValidation(
            "Authorization",
            $"AWS4-HMAC-SHA256 Credential={endpoints.AccessKeyId}/20260101/{endpoints.Region}/ec2/aws4_request, SignedHeaders=host, Signature=0");

        using HttpResponseMessage response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        XDocument doc = XDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));

        List<(string Subnet, string Vpc, string Zone)> subnets = [.. doc.Descendants().Where(e => e.Name.LocalName == "item" && e.Elements().Any(c => c.Name.LocalName == "subnetId")).Select(
            e => (
                Subnet: e.Elements().First(c => c.Name.LocalName == "subnetId").Value,
                Vpc: e.Elements().FirstOrDefault(c => c.Name.LocalName == "vpcId")?.Value ?? string.Empty,
                Zone: e.Elements().FirstOrDefault(c => c.Name.LocalName == "availabilityZone")?.Value ?? string.Empty))];

        IGrouping<string, (string Subnet, string Vpc, string Zone)>? vpc = subnets.GroupBy(s => s.Vpc).Where(g => g.Select(s => s.Zone).Distinct().Count() >= 2).FirstOrDefault();

        if (vpc is null)
        {
            throw new InvalidOperationException("DescribeSubnets did not return a VPC with subnets in two Availability Zones.");
        }

        return new ElbNetwork(vpc.Key, [.. vpc.OrderBy(s => s.Zone, StringComparer.Ordinal).GroupBy(s => s.Zone).Select(g => g.First().Subnet).Take(2)]);
    }

    /// <summary>Whether the next <see cref="Create"/> targets floci or real AWS.</summary>
    public bool UseEmulator => endpoints.UseEmulator;

    /// <summary>
    /// A fresh client per demo run. Production would hold one for the process lifetime; a page
    /// that can be re-run after the endpoint configuration changed wants a new one each time.
    /// </summary>
    public IAmazonElasticLoadBalancingV2 Create()
    {
        // Real AWS. The credentials go too — the SDK's own chain (environment, profile, SSO, IMDS)
        // is what a production app uses, and the static "test"/"test" pair would be rejected.
        // Retries come back to the SDK default, because the reason they were off is a
        // lab-ergonomics one that does not apply here.
        if (!endpoints.UseEmulator)
        {
            return new AmazonElasticLoadBalancingV2Client(new AmazonElasticLoadBalancingV2Config
            {
                RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(endpoints.Region),
            });
        }

        AmazonElasticLoadBalancingV2Config config = new AmazonElasticLoadBalancingV2Config
        {
            // The SDK default is 4 retries with backoff, which against a stopped emulator turns
            // one refused connection into ~8 s and a whole run into a minute of "Running…". Two
            // reasons to turn it off here: a page whose whole job is to show "the emulator is
            // down" has to say so quickly, and the request shown beside each step is meant to be
            // *the* request — silently sending five would make the page lie about the wire.
            // A production app against real ElbV2 wants the retries; this is the second and
            // last emulator-shaped line in the sample.
            MaxErrorRetry = 0,
        }.ForFloci(endpoints);

        return new AmazonElasticLoadBalancingV2Client(endpoints.Credentials(), config);
    }
}

/// <summary>The VPC and the two subnets a load balancer is built in.</summary>
public sealed record ElbNetwork(string VpcId, IReadOnlyList<string> SubnetIds);
