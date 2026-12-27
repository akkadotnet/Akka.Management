//-----------------------------------------------------------------------
// <copyright file="EcsServiceDiscovery.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2021 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2021 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Amazon.ECS;
using Amazon.ECS.Model;

namespace Akka.Discovery.AwsApi.Ecs
{
    public class EcsServiceDiscovery : ServiceDiscovery
    {
        public static readonly EcsTagComparer TagComparer = new ();
        
        private readonly EcsServiceDiscoverySettings _settings;
        private readonly Tag[] _tags;

        private AmazonECSClient? _clientDoNotUseDirectly;

        private AmazonECSClient EcsClient
        {
            get
            {
                if (_clientDoNotUseDirectly != null)
                    return _clientDoNotUseDirectly;

                var clientConfig = new AmazonECSConfig();

                _clientDoNotUseDirectly = new AmazonECSClient(clientConfig);
                return _clientDoNotUseDirectly;
            }
        }
        
        // Backward compatibility constructor
        public EcsServiceDiscovery(ExtendedActorSystem system)
            : this(system, system.Settings.Config.GetConfig(AwsEcsDiscovery.DefaultConfigPath))
        {
        }
        
        public EcsServiceDiscovery(ExtendedActorSystem system, Configuration.Config config)
        {
            _settings = EcsServiceDiscoverySettings.Create(config);
            _tags = _settings.Tags.ToArray();
        }
        
        public override async Task<Resolved> Lookup(Lookup lookup, TimeSpan resolveTimeout)
        {
            using var cts = new CancellationTokenSource(resolveTimeout);
            var addresses = await ResolveTargets(EcsClient, _settings.Cluster, lookup.ServiceName, _tags, cts.Token);
            return new Resolved(lookup.ServiceName, addresses);
        }

        internal static async Task<List<ResolvedTarget>> ResolveTargets(
            AmazonECSClient ecsClient,
            string cluster,
            string serviceName,
            Tag[] tags,
            CancellationToken token)
        {
            const int batchSize = 100;
            var taskArns = await ListTaskArns(ecsClient, cluster, serviceName, token);
            var addresses = new List<ResolvedTarget>(taskArns.Count);
            for (var offset = 0; offset < taskArns.Count; offset += batchSize)
            {
                var response = await ecsClient.DescribeTasksAsync(new DescribeTasksRequest
                {
                    Cluster = cluster,
                    Tasks = taskArns.Count <= batchSize
                        ? taskArns
                        : taskArns.GetRange(offset, Math.Min(batchSize, taskArns.Count - offset)),
                    Include = [TaskField.TAGS]
                }, token);
                if (token.IsCancellationRequested)
                    break;

                foreach (var task in response.Tasks)
                {
                    if (!MatchesTags(task.Tags, tags))
                        continue;

                    // Sidecars commonly share the task IP.
                    string? previousAddress = null;
                    foreach (var container in task.Containers)
                    {
                        foreach (var networkInterface in container.NetworkInterfaces)
                        {
                            var address = networkInterface.PrivateIpv4Address;
                            if (address != null && address == previousAddress)
                                continue;

                            previousAddress = address;
                            IPAddress.TryParse(address, out var ip);
                            addresses.Add(new ResolvedTarget(address, null, ip));
                        }
                    }
                }
            }

            return addresses;
        }

        internal static bool MatchesTags(List<Tag> taskTags, ReadOnlySpan<Tag> configuredTags)
        {
            if (taskTags.Count == 0)
                return true;
            if (taskTags.Count > configuredTags.Length)
                return false;

            // Each configured tag can match only once, even when the task has duplicate tags.
            Span<bool> used = configuredTags.Length <= 128
                ? stackalloc bool[configuredTags.Length]
                : new bool[configuredTags.Length];
            used.Clear();
            foreach (var tag in taskTags)
            {
                var index = 0;
                while (index < configuredTags.Length && (used[index] || !TagComparer.Equals(tag, configuredTags[index])))
                    index++;

                if (index == configuredTags.Length)
                    return false;

                used[index] = true;
            }

            return true;
        }

        private static async Task<List<string>> ListTaskArns(
            AmazonECSClient ecsClient,
            string cluster,
            string serviceName,
            CancellationToken token)
        {
            var listTaskRequest = new ListTasksRequest
            {
                Cluster = cluster,
                ServiceName = serviceName,
                DesiredStatus = DesiredStatus.RUNNING
            };
            
            var accumulator = new List<string>();
            do
            {
                var listTaskResult = await ecsClient.ListTasksAsync(listTaskRequest, token);
                if (token.IsCancellationRequested)
                    break;
                accumulator.AddRange(listTaskResult.TaskArns);
                listTaskRequest.NextToken = listTaskResult.NextToken;
            } while (listTaskRequest.NextToken != null);

            return accumulator;
        }
    }

    public sealed class AwsTag : IEquatable<AwsTag>
    {
        public bool Equals(AwsTag? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return Key == other.Key && Value == other.Value;
        }

        public override bool Equals(object? obj)
        {
            return ReferenceEquals(this, obj) || obj is AwsTag other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return (Key.GetHashCode() * 397) ^ Value.GetHashCode();
            }
        }

        public AwsTag(string key, string value)
        {
            Key = key;
            Value = value;
        }

        public string Key { get; }
        public string Value { get; }
    }
}