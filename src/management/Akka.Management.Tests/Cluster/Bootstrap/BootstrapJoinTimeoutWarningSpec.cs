//-----------------------------------------------------------------------
// <copyright file="BootstrapJoinTimeoutWarningSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading.Tasks;
using Akka.Configuration;
using Akka.Management.Cluster.Bootstrap;
using Xunit;

namespace Akka.Management.Tests.Cluster.Bootstrap
{
    public sealed class BootstrapJoinTimeoutWarningSpec(ITestOutputHelper output)
    {
        [Theory(DisplayName = "Cluster Bootstrap warns once when its seed join timeout is disabled")]
        [InlineData(null, 1, null)]
        [InlineData("off", 1, null)]
        [InlineData("45s", 0, 45)]
        public async Task Should_Warn_WhenSeedJoinTimeoutIsDisabled(
            string? configuredTimeout, int expectedWarnings, int? expectedSeconds)
        {
            var config = ConfigurationFactory.ParseString("""
                akka.actor.provider = cluster
                akka.remote.dot-netty.tcp.port = 0
                akka.management.cluster.bootstrap.contact-point-discovery {
                  discovery-method = config
                  service-name = bootstrap-join-timeout-test
                }
                """);

            if (configuredTimeout is not null)
            {
                config = ConfigurationFactory
                    .ParseString($"akka.cluster.shutdown-after-unsuccessful-join-seed-nodes = {configuredTimeout}")
                    .WithFallback(config);
            }

            using var kit = new TestKit.Xunit.TestKit(config, output: output);
            try
            {
                var bootstrap = ClusterBootstrap.Get(kit.Sys);
                bootstrap.SetSelfContactPoint(new Uri("http://localhost:8558/"));

                await kit.EventFilter.Warning(contains: "shutdown-after-unsuccessful-join-seed-nodes = off")
                    .ExpectAsync(expectedWarnings, async () =>
                    {
                        await bootstrap.Start();
                        await bootstrap.Start();
                    }, TimeSpan.FromSeconds(1));

                TimeSpan? expectedTimeout = expectedSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
                Assert.Equal(expectedTimeout, Akka.Cluster.Cluster.Get(kit.Sys).Settings.ShutdownAfterUnsuccessfulJoinSeedNodes);
            }
            finally
            {
                await kit.Sys.Terminate();
            }
        }
    }
}
