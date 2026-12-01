// Copyright 2026 Google LLC
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitHub.Runner.Worker;
using GitHub.Runner.Worker.Container;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GitHub.Runner.Common.Tests.Worker
{
    public sealed class KubernetesManagerL0
    {
        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void ApplyRunnerPodLink_AddsLabelAndOwnerReference()
        {
            var pod = new V1Pod { Metadata = new V1ObjectMeta { Labels = new Dictionary<string, string> { { "managed-by", "runner" } } } };
            var runnerPod = new V1Pod { Metadata = new V1ObjectMeta { Name = "pool-abc123", Uid = "uid-1" } };

            KubernetesManager.ApplyRunnerPodLink(pod, "pool-abc123", KubernetesManager.BuildRunnerPodOwnerReference(runnerPod));

            Assert.Equal("pool-abc123", pod.Metadata.Labels[KubernetesManager.RunnerPodLabelKey]);
            Assert.Equal("runner", pod.Metadata.Labels["managed-by"]);
            var ownerRef = Assert.Single(pod.Metadata.OwnerReferences);
            Assert.Equal("v1", ownerRef.ApiVersion);
            Assert.Equal("Pod", ownerRef.Kind);
            Assert.Equal("pool-abc123", ownerRef.Name);
            Assert.Equal("uid-1", ownerRef.Uid);
            Assert.Null(ownerRef.Controller);
            Assert.Null(ownerRef.BlockOwnerDeletion);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void ApplyRunnerPodLink_SkipsLabelForLongNameAndOwnerRefWhenMissingUid()
        {
            var pod = new V1Pod { Metadata = new V1ObjectMeta() };
            var longName = new string('a', 64);
            var runnerPodWithoutUid = new V1Pod { Metadata = new V1ObjectMeta { Name = longName } };

            KubernetesManager.ApplyRunnerPodLink(pod, longName, KubernetesManager.BuildRunnerPodOwnerReference(runnerPodWithoutUid));

            Assert.True(pod.Metadata.Labels == null || !pod.Metadata.Labels.ContainsKey(KubernetesManager.RunnerPodLabelKey));
            Assert.Null(pod.Metadata.OwnerReferences);
        }

        public static IEnumerable<object[]> JobContainerEnvCases => new List<object[]>
        {
            // Forwards container.env, skips HOME and empty/null values, defaults CI and GITHUB_ACTIONS.
            new object[]
            {
                new Dictionary<string, string> { ["MAXTEXT_PACKAGE_EXTRA"] = "tpu", ["HOME"] = "/github/home", ["TPU_SKIP_MDS_QUERY"] = "", ["NULL_VALUE"] = null },
                null,
                new Dictionary<string, string> { ["MAXTEXT_PACKAGE_EXTRA"] = "tpu", ["CI"] = "true", ["GITHUB_ACTIONS"] = "true" },
            },
            // An explicit CI is kept, and template env wins on name clashes without duplicate entries.
            new object[]
            {
                new Dictionary<string, string> { ["CI"] = "false", ["SHARED"] = "workflow", ["WORKFLOW_ONLY"] = "1" },
                new List<V1EnvVar> { new V1EnvVar { Name = "SHARED", Value = "template" }, new V1EnvVar { Name = "XDG_CACHE_HOME", Value = "/__w/.cache/bazel" } },
                new Dictionary<string, string> { ["CI"] = "false", ["SHARED"] = "template", ["WORKFLOW_ONLY"] = "1", ["GITHUB_ACTIONS"] = "true", ["XDG_CACHE_HOME"] = "/__w/.cache/bazel" },
            },
            // Empty container.env and template env still get the defaults.
            new object[]
            {
                new Dictionary<string, string>(),
                new List<V1EnvVar>(),
                new Dictionary<string, string> { ["CI"] = "true", ["GITHUB_ACTIONS"] = "true" },
            },
            // CI set to '' suppresses the default (and stays unset), like V1.
            new object[]
            {
                new Dictionary<string, string> { ["CI"] = "" },
                null,
                new Dictionary<string, string> { ["GITHUB_ACTIONS"] = "true" },
            },
            // GITHUB_ACTIONS is always forced to true, only an exact HOME is dropped, and the template
            // can still override a default without leaving a duplicate.
            new object[]
            {
                new Dictionary<string, string> { ["GITHUB_ACTIONS"] = "false", ["Home"] = "/x" },
                new List<V1EnvVar> { new V1EnvVar { Name = "CI", Value = "false" } },
                new Dictionary<string, string> { ["Home"] = "/x", ["CI"] = "false", ["GITHUB_ACTIONS"] = "true" },
            },
        };

        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [MemberData(nameof(JobContainerEnvCases))]
        public void CreateJobContainer_BuildsEnvFromContainerEnvAndTemplate(Dictionary<string, string> containerEnv, List<V1EnvVar> templateEnv, Dictionary<string, string> expected)
        {
            var jobContainer = new ContainerInfo { ContainerImage = "image" };
            foreach (var env in containerEnv)
            {
                jobContainer.ContainerEnvironmentVariables[env.Key] = env.Value;
            }

            var container = KubernetesManager.CreateJobContainer(jobContainer, isMtlsEnabled: false, resources: null, templateVolumeMounts: null, templateEnv: templateEnv);

            // ToDictionary throws on duplicate names, so this also checks there are none.
            Assert.Equal(expected, container.Env.ToDictionary(e => e.Name, e => e.Value));
        }

        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData("Pending", null, false, false)]
        [InlineData("Pending", null, true, true)]
        [InlineData("Running", null, true, true)]
        [InlineData("Unknown", null, false, true)]
        [InlineData("Failed", "Evicted", false, true)]
        [InlineData("Failed", "evicted", false, true)]
        [InlineData("Failed", "NodeShutdown", false, true)]
        [InlineData("Failed", "Terminated", false, true)]
        [InlineData("Failed", "UnexpectedAdmissionError", false, true)]
        [InlineData("Failed", "OutOfnvidia.com/gpu", false, true)]
        [InlineData("Failed", "Error", false, false)]
        [InlineData("Failed", null, false, false)]
        public void IsWorkflowPodLost_OnlyForNodeLevelFailures(string phase, string reason, bool deleting, bool expected)
        {
            var pod = new V1Pod
            {
                Metadata = new V1ObjectMeta { DeletionTimestamp = deleting ? DateTime.UtcNow : null },
                Status = new V1PodStatus { Phase = phase, Reason = reason }
            };

            Assert.Equal(expected, KubernetesManager.IsWorkflowPodLost(pod, out var why));
            Assert.Equal(expected, !string.IsNullOrEmpty(why));
        }

        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData(null, 3)]
        [InlineData("0", 3)]
        [InlineData("-1", 3)]
        [InlineData("abc", 3)]
        [InlineData("1", 1)]
        [InlineData("5", 5)]
        [InlineData("50", 10)]
        public void ParseMaxWorkflowPodAttempts_DefaultsToThreeAndCapsAtTen(string value, int expected)
        {
            Assert.Equal(expected, KubernetesManager.ParseMaxWorkflowPodAttempts(value));
        }

        // Each status read is "404", "deleting" (Running + deletionTimestamp) or "running".
        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData("404,running", false, 2, null)]
        [InlineData("deleting,running", false, 2, null)]
        [InlineData("404,404,404", false, 3, "was deleted before it started")]
        [InlineData("404", true, 1, "Runner pod pool-abc123 is being deleted")]
        public async Task PrepareJobAsync_RecreatesLostWorkflowPod(string reads, bool runnerPodGoneOnRetry, int expectedCreates, string expectedError)
        {
            var coreV1 = new Mock<ICoreV1Operations>();
            var jobContainer = new ContainerInfo { ContainerImage = "image", IsJobContainer = true };

            var prepare = RunPrepareJobAsync(coreV1, jobContainer, reads, runnerPodGoneOnRetry);
            if (expectedError == null)
            {
                await prepare;
                Assert.Equal("10.0.0.1", jobContainer.ContainerIP);
            }
            else
            {
                var ex = await Assert.ThrowsAnyAsync<Exception>(() => prepare);
                Assert.Contains(expectedError, ex.Message);
            }

            coreV1.Verify(c => c.CreateNamespacedPodWithHttpMessagesAsync(It.IsAny<V1Pod>(), "ns", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()), Times.Exactly(expectedCreates));
            // The job has no registry credentials, so no pull secret is created.
            Assert.Empty(CallArguments<V1Secret>(coreV1, nameof(ICoreV1Operations.CreateNamespacedSecretWithHttpMessagesAsync)));
        }

        // The last value is the registry key expected in the docker config, or null when no secret is built.
        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData("us-west1-docker.pkg.dev/proj/repo/image@sha256:abc", "_json_key", "{\"private_key\": \"k\"}", true, "us-west1-docker.pkg.dev")]
        [InlineData("ubuntu:24.04", "user", "pass", true, "https://index.docker.io/v1/")]
        [InlineData("registry.example:5000/team/image", "user", "pass", true, "registry.example:5000")]
        [InlineData("ghcr.io/org/image", "user", "", true, null)] // e.g. a fork PR, where secrets are empty
        [InlineData("ghcr.io/org/image", null, "pass", true, null)]
        [InlineData("ghcr.io/org/image", "user", "pass", false, null)] // no owner, so nothing would clean it up
        public void BuildImagePullSecret_OnlyWithCredentialsAndOwner(string image, string username, string password, bool hasOwner, string expectedServer)
        {
            var jobContainer = new ContainerInfo
            {
                ContainerImage = image,
                RegistryServer = DockerUtil.ParseRegistryHostnameFromImageName(image),
                RegistryAuthUsername = username,
                RegistryAuthPassword = password,
            };
            var ownerRef = hasOwner ? new V1OwnerReference { ApiVersion = "v1", Kind = "Pod", Name = "pool-abc123", Uid = "uid-1" } : null;

            var secret = KubernetesManager.BuildImagePullSecret(jobContainer, "pool-abc123", ownerRef);

            if (expectedServer == null)
            {
                Assert.Null(secret);
                return;
            }
            Assert.Equal("pull-pool-abc123", secret.Metadata.Name);
            Assert.Equal("kubernetes.io/dockerconfigjson", secret.Type);
            Assert.True(secret.Immutable);
            Assert.Same(ownerRef, Assert.Single(secret.Metadata.OwnerReferences));
            Assert.Equal("pool-abc123", secret.Metadata.Labels[KubernetesManager.RunnerPodLabelKey]);
            var entry = JObject.Parse(Encoding.UTF8.GetString(secret.Data[".dockerconfigjson"]))["auths"][expectedServer];
            Assert.Equal(username, (string)entry["username"]);
            Assert.Equal(password, (string)entry["password"]);
            Assert.Equal($"{username}:{password}", Encoding.UTF8.GetString(Convert.FromBase64String((string)entry["auth"])));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void AddImagePullSecret_KeepsTemplateSecrets()
        {
            var pod = new V1Pod { Spec = new V1PodSpec { ImagePullSecrets = new List<V1LocalObjectReference> { new V1LocalObjectReference { Name = "from-template" } } } };

            KubernetesManager.AddImagePullSecret(pod, "pull-pool-abc123");
            KubernetesManager.AddImagePullSecret(pod, null);

            Assert.Equal(new[] { "from-template", "pull-pool-abc123" }, pod.Spec.ImagePullSecrets.Select(s => s.Name));
        }

        // The pull secret is created once, before the pod, so a recreated pod reuses it. If it can't be created
        // (e.g. 403 because the runner's Role doesn't allow it yet), the job still starts, without it.
        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData("404,running", "created", "pull-pool-abc123")]
        [InlineData("running", "Forbidden", null)]
        [InlineData("running", "Conflict", null)]
        [InlineData("running", "timeout", null)] // an HTTP timeout, not the job being cancelled
        public async Task PrepareJobAsync_CreatesImagePullSecretOnce(string reads, string secretCreate, string expectedPullSecret)
        {
            var coreV1 = new Mock<ICoreV1Operations>();
            var createSecret = coreV1.Setup(c => c.CreateNamespacedSecretWithHttpMessagesAsync(It.IsAny<V1Secret>(), "ns", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()));
            Exception secretCreateError = secretCreate switch
            {
                "created" => null,
                "timeout" => new TaskCanceledException(),
                var status => HttpError(Enum.Parse<HttpStatusCode>(status)),
            };
            if (secretCreateError == null)
            {
                createSecret.ReturnsAsync(new HttpOperationResponse<V1Secret> { Body = new V1Secret() });
            }
            else
            {
                createSecret.ThrowsAsync(secretCreateError);
            }
            var jobContainer = new ContainerInfo { ContainerImage = "registry.example/team/image", IsJobContainer = true, RegistryServer = "registry.example", RegistryAuthUsername = "user", RegistryAuthPassword = "pass" };
            var pullSecretsAtPodCreate = new List<string>();

            await RunPrepareJobAsync(coreV1, jobContainer, reads, pullSecretsAtPodCreate: pullSecretsAtPodCreate);

            var secret = Assert.Single(CallArguments<V1Secret>(coreV1, nameof(ICoreV1Operations.CreateNamespacedSecretWithHttpMessagesAsync)));
            Assert.Equal("pull-pool-abc123", secret.Metadata.Name);
            // Recorded as each pod was created: every attempt passes the same pod object, so looking at it
            // afterwards would only show its final state.
            Assert.Equal(Enumerable.Repeat(expectedPullSecret, reads.Split(',').Length), pullSecretsAtPodCreate);
        }

        // Runs PrepareJobAsync as runner pod "pool-abc123" in namespace "ns", with the pod calls mocked.
        private async Task RunPrepareJobAsync(Mock<ICoreV1Operations> coreV1, ContainerInfo jobContainer, string reads, bool runnerPodGoneOnRetry = false, List<string> pullSecretsAtPodCreate = null, [CallerMemberName] string testName = "")
        {
            var client = new Mock<IKubernetes>();
            client.Setup(c => c.CoreV1).Returns(coreV1.Object);
            coreV1.Setup(c => c.CreateNamespacedPodWithHttpMessagesAsync(It.IsAny<V1Pod>(), "ns", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
                .Callback(new InvocationAction(call => pullSecretsAtPodCreate?.Add(((V1Pod)call.Arguments[0]).Spec.ImagePullSecrets?.SingleOrDefault()?.Name)))
                .ReturnsAsync(new HttpOperationResponse<V1Pod> { Body = new V1Pod() });
            coreV1.Setup(c => c.DeleteNamespacedPodWithHttpMessagesAsync(It.IsAny<string>(), "ns", It.IsAny<V1DeleteOptions>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<bool?>(), It.IsAny<bool?>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(NotFound());
            var runnerPodReads = 0;
            coreV1.Setup(c => c.ReadNamespacedPodWithHttpMessagesAsync("pool-abc123", "ns", It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
                .Returns(() => runnerPodGoneOnRetry && runnerPodReads++ > 0
                    ? throw NotFound()
                    : Task.FromResult(new HttpOperationResponse<V1Pod> { Body = new V1Pod { Metadata = new V1ObjectMeta { Name = "pool-abc123", Uid = "uid-1" } } }));
            var statusReads = new Queue<string>(reads.Split(','));
            coreV1.Setup(c => c.ReadNamespacedPodStatusWithHttpMessagesAsync(It.IsAny<string>(), "ns", It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
                .Returns(() => statusReads.Dequeue() switch
                {
                    "404" => throw NotFound(),
                    var read => Task.FromResult(new HttpOperationResponse<V1Pod>
                    {
                        Body = new V1Pod
                        {
                            Metadata = new V1ObjectMeta { DeletionTimestamp = read == "deleting" ? DateTime.UtcNow : null },
                            Status = new V1PodStatus { Phase = "Running", PodIP = "10.0.0.1" }
                        }
                    }),
                });

            var ec = new Mock<IExecutionContext>();
            ec.Setup(x => x.Global).Returns(new GlobalContext());
            ec.Setup(x => x.JobContext).Returns(new JobContext());
            ec.Setup(x => x.CancellationToken).Returns(CancellationToken.None);
            using var hc = new TestHostContext(this, testName);
            var manager = new KubernetesManager { PollInterval = TimeSpan.Zero, RecreateDelay = TimeSpan.Zero };
            manager.Initialize(hc);
            manager.SetK8sClient(client.Object, "ns");

            Environment.SetEnvironmentVariable("ACTIONS_RUNNER_POD_NAME", "pool-abc123");
            Environment.SetEnvironmentVariable("ACTIONS_RUNNER_CONTAINER_HOOK_TEMPLATE", "/nonexistent/extension.yaml");
            try
            {
                await manager.PrepareJobAsync(ec.Object, new List<ContainerInfo> { jobContainer });
            }
            finally
            {
                Environment.SetEnvironmentVariable("ACTIONS_RUNNER_POD_NAME", null);
                Environment.SetEnvironmentVariable("ACTIONS_RUNNER_CONTAINER_HOOK_TEMPLATE", null);
            }
        }

        // The object passed to every call of the given create method.
        private static List<T> CallArguments<T>(Mock<ICoreV1Operations> coreV1, string method)
        {
            return coreV1.Invocations.Where(i => i.Method.Name == method).Select(i => (T)i.Arguments[0]).ToList();
        }

        private static HttpOperationException NotFound()
        {
            return HttpError(HttpStatusCode.NotFound);
        }

        private static HttpOperationException HttpError(HttpStatusCode status)
        {
            return new HttpOperationException { Response = new HttpResponseMessageWrapper(new HttpResponseMessage(status), string.Empty) };
        }
    }
}
