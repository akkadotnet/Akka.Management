// -----------------------------------------------------------------------
//  <copyright file="ClusterSingletonSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2022 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Hosting;
using Akka.Discovery.Azure.Tests;
using Akka.Event;
using Akka.Hosting;
using Akka.Remote.Hosting;
using Xunit;

namespace Akka.Coordination.Azure.Tests
{
    [Collection(nameof(AzuriteSpecs))]
    public class ClusterSingletonSpec: Hosting.TestKit.TestKit
    {
        private class EchoActor : ActorBase
        {
            protected override bool Receive(object message)
            {
                Sender.Tell(message);
                return true;
            }
        }
        
        private enum SingletonKey
        { }

        // Completes when the singleton manager logs the outcome of its lease request.
        private sealed class LeaseLogListener : ReceiveActor
        {
            public LeaseLogListener(TaskCompletionSource<Done> leaseRequested)
            {
                Receive<Info>(info =>
                {
                    if (info.Message?.ToString()?.StartsWith("Acquire lease result") ?? false)
                        leaseRequested.TrySetResult(Done.Instance);
                });
            }
        }

        private readonly TaskCompletionSource<Done> _leaseRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string _connectionString;
        private readonly AzuriteFixture _fixture;
        
        public ClusterSingletonSpec(ITestOutputHelper output, AzuriteFixture fixture): base("TestCluster", output)
        {
            _fixture = fixture;
            _connectionString = _fixture.ConnectionString;
            Util.Cleanup(_connectionString).GetAwaiter().GetResult();
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            var options = new AzureLeaseOption
            {
                ConnectionString = _connectionString,
                ContainerName = "akka-coordination-lease"
            };
            builder
                .WithRemoting()
                .WithClustering()
                .WithAzureLease(options)
                .WithSingleton<SingletonKey>(
                    "Echo-singleton", 
                    Props.Create(() => new EchoActor()),
                    new ClusterSingletonOptions
                    {
                        LeaseImplementation = options
                    })
                .AddStartup((system, registry) =>
                {
                    // Listen before the node joins: the singleton manager asks for its lease as soon as the node
                    // is up, which can be before the test body runs.
                    var listener = system.ActorOf(Props.Create(() => new LeaseLogListener(_leaseRequested)));
                    system.EventStream.Subscribe(listener, typeof(Info));

                    var cluster = Cluster.Cluster.Get(system);
                    cluster.Join(cluster.SelfAddress);
                });
        }

        [Fact(DisplayName = "WithAzureLease and Cluster.Singleton should work")]
        public async Task ClusterSingletonWithAzureLeaseShouldWork()
        {
            var tcs = new TaskCompletionSource<Done>();
            var cluster = Cluster.Cluster.Get(Sys);
            cluster.RegisterOnMemberUp(() =>
            {
                tcs.SetResult(Done.Instance);
            });
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
            
            var singleton = ActorRegistry.Get<SingletonKey>();
            Assert.Equal("test", (await singleton.Ask("test")));

            await _leaseRequested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }
}