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

    [Fact(DisplayName = "ECS should preserve tag matching including duplicate tags")]
    public async Task Should_ConsumeEachConfiguredTagOnce_When_FilteringTasks()
    {
        var tag = new Tag { Key = "app", Value = "demo" };
        using var client = new FakeEcsClient(4)
        {
            Tags = [[], [tag], [tag, tag], [new Tag { Key = "app", Value = "other" }]]
        };
        var targets = await EcsServiceDiscovery.ResolveTargets(client, "cluster", "service",
            [tag, new Tag { Key = "env", Value = "test" }],
            TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" }, targets.Select(t => t.Host));
    }

    [Theory(DisplayName = "ECS should match tasks with no unmatched tags")]
    [MemberData(nameof(UtilsSpec.TagDataSource), MemberType = typeof(UtilsSpec))]
    public void Should_Match_When_AllTaskTagsAreConfigured(List<Tag> taskTags, List<Tag> configured, List<Tag> unmatched)
    {
        Assert.Equal(unmatched.Count == 0, EcsServiceDiscovery.MatchesTags(taskTags, configured.ToArray()));
    }

    [Fact(DisplayName = "ECS should match duplicate tags independently of order")]
    public void Should_Match_When_DuplicatesAreConfigured()
    {
        var app = new Tag { Key = "app", Value = "demo" };
        var env = new Tag { Key = "env", Value = "test" };
        Assert.True(EcsServiceDiscovery.MatchesTags([env, app, app], [app, env, app]));
        Assert.False(EcsServiceDiscovery.MatchesTags([app], []));
        Assert.True(EcsServiceDiscovery.MatchesTags([app], Enumerable.Repeat(env, 128).Append(app).ToArray()));
    }

    private sealed class FakeEcsClient(int count)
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
            Assert.Contains(TaskField.TAGS.Value, request.Include);
            return Task.FromResult(new DescribeTasksResponse
            {
                Tasks = request.Tasks.Select(id => new Amazon.ECS.Model.Task
                {
                    Tags = Tags?[int.Parse(id) - 1] ?? [],
                    Containers = Containers ?? [new Container
                    {
                        NetworkInterfaces = [new NetworkInterface { PrivateIpv4Address = $"10.0.0.{id}" }]
                    }]
                }).ToList()
            });
        }
    }
}
