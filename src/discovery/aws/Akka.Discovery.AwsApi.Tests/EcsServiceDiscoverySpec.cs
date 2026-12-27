#nullable enable

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Discovery.AwsApi.Ecs;
using Amazon;
using Amazon.ECS;
using Amazon.ECS.Model;
using Amazon.Runtime;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Akka.Discovery.AwsApi.Tests;

public sealed class EcsServiceDiscoverySpec
{
    [Theory(DisplayName = "ECS should preserve task order across pages and describe batches")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(205)]
    public async Task Should_PreserveOrder_When_BatchingTasks(int count)
    {
        using var client = new FakeEcsClient(count);
        var targets = await EcsServiceDiscovery.ResolveTargets(client, "cluster", "service",
            [], TestContext.Current.CancellationToken);

        Assert.Equal(Enumerable.Range(1, count).Select(i => $"10.0.0.{i}"), targets.Select(t => t.Host));
        Assert.Equal((count + 99) / 100, client.DescribeCalls);
    }

    [Fact(DisplayName = "ECS should skip consecutive sidecar duplicates within each task")]
    public async Task Should_SkipRepeatedAddresses_When_SidecarsShareAnIp()
    {
        using var client = new FakeEcsClient(2)
        {
            Containers = new[] { "10.0.0.1", "10.0.0.1", "10.0.0.2", "10.0.0.1" }
                .Select(ip => new Container
                {
                    NetworkInterfaces = [new NetworkInterface { PrivateIpv4Address = ip }]
                }).ToList()
        };

        var targets = await EcsServiceDiscovery.ResolveTargets(client, "cluster", "service",
            [], TestContext.Current.CancellationToken);

        var expectedPerTask = new[] { "10.0.0.1", "10.0.0.2", "10.0.0.1" };
        Assert.Equal(expectedPerTask.Concat(expectedPerTask), targets.Select(t => t.Host));
    }

    [Theory(DisplayName = "ECS should require every configured tag and ignore extra task tags")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_FilterByRequiredTags_When_TasksHaveAdditionalTags(bool filter)
    {
        var production = new Tag { Key = "environment", Value = "production" };
        var cluster = new Tag { Key = "aws:ecs:clusterName", Value = "cluster" };
        var service = new Tag { Key = "aws:ecs:serviceName", Value = "service" };
        using var client = new FakeEcsClient(6, expectTags: filter)
        {
            Tags =
            [
                [production],
                [new Tag { Key = "environment", Value = "staging" }],
                [production, new Tag { Key = "team", Value = "payments" }],
                [],
                [cluster, service],
                [cluster, production, service]
            ]
        };

        var targets = await EcsServiceDiscovery.ResolveTargets(client, "cluster", "service",
            filter ? [new Tag { Key = "environment", Value = "production" }] : [],
            TestContext.Current.CancellationToken);

        int[] expected = filter ? [1, 3, 6] : [1, 2, 3, 4, 5, 6];
        Assert.Equal(expected.Select(i => $"10.0.0.{i}"), targets.Select(t => t.Host));
    }

    [Theory(DisplayName = "ECS should match when no configured tags are missing")]
    [MemberData(nameof(UtilsSpec.TagDataSource), MemberType = typeof(UtilsSpec))]
    public void Should_Match_When_AllConfiguredTagsArePresent(List<Tag> configured, List<Tag> taskTags, List<Tag> missing)
    {
        Assert.Equal(missing.Count == 0, EcsServiceDiscovery.MatchesTags(taskTags, configured.ToArray()));
    }

    [Fact(DisplayName = "ECS should match a single required tag by both key and value")]
    public void Should_RequireMatchingKeyAndValue_When_OneTagIsConfigured()
    {
        Tag[] required = [new Tag { Key = "env", Value = "prod" }];
        var tags = new List<Tag>
        {
            new() { Key = "env", Value = "test" },
            new() { Key = "team", Value = "prod" }
        };

        Assert.False(EcsServiceDiscovery.MatchesTags(tags, required));
        tags[0].Value = "prod";
        Assert.True(EcsServiceDiscovery.MatchesTags(tags, required));
    }

    [Fact(DisplayName = "ECS should match required tags in any order among extra task tags")]
    public void Should_MatchRequiredTags_When_TaskHasManyUniqueTags()
    {
        var tags = Enumerable.Range(1, 50)
            .Select(i => new Tag { Key = $"key-{i}", Value = "value" })
            .ToList();

        Assert.True(EcsServiceDiscovery.MatchesTags(tags, [tags[^1], tags[0]]));
    }

    private sealed class FakeEcsClient(int count, bool expectTags = false)
        : AmazonECSClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public List<List<Tag>>? Tags { get; init; }
        public List<Container>? Containers { get; init; }
        public int DescribeCalls { get; private set; }

        public override Task<ListTasksResponse> ListTasksAsync(ListTasksRequest request, CancellationToken cancellationToken)
        {
            var start = int.Parse(request.NextToken ?? "0");
            var ids = Enumerable.Range(1, count).Skip(start).Take(60).Select(i => i.ToString()).ToList();
            var next = start + ids.Count;
            return Task.FromResult(new ListTasksResponse
            {
                TaskArns = ids,
                NextToken = next < count ? next.ToString() : null
            });
        }

        public override Task<DescribeTasksResponse> DescribeTasksAsync(DescribeTasksRequest request, CancellationToken cancellationToken)
        {
            DescribeCalls++;
            Assert.InRange(request.Tasks.Count, 1, 100);
            var includesTags = request.Include?.Contains(TaskField.TAGS.Value) == true;
            Assert.Equal(expectTags, includesTags);
            return Task.FromResult(new DescribeTasksResponse
            {
                Tasks = request.Tasks.Select(id => new Amazon.ECS.Model.Task
                {
                    Tags = includesTags ? Tags?[int.Parse(id) - 1] ?? [] : null,
                    Containers = Containers ?? [new Container
                    {
                        NetworkInterfaces = [new NetworkInterface { PrivateIpv4Address = $"10.0.0.{id}" }]
                    }]
                }).ToList()
            });
        }
    }
}
