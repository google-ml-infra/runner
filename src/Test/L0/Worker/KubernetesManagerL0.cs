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
using System.Linq.Expressions;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GitHub.DistributedTask.WebApi;
using GitHub.Runner.Worker;
using GitHub.Runner.Worker.Container;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Moq;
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
            var client = new Mock<IKubernetes>();
            client.Setup(c => c.CoreV1).Returns(coreV1.Object);
            coreV1.Setup(c => c.CreateNamespacedPodWithHttpMessagesAsync(It.IsAny<V1Pod>(), "ns", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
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
            using var hc = new TestHostContext(this);
            var manager = new KubernetesManager { PollInterval = TimeSpan.Zero, RecreateDelay = TimeSpan.Zero };
            manager.Initialize(hc);
            manager.SetK8sClient(client.Object, "ns");
            var jobContainer = new ContainerInfo { ContainerImage = "image", IsJobContainer = true };

            Environment.SetEnvironmentVariable("ACTIONS_RUNNER_POD_NAME", "pool-abc123");
            Environment.SetEnvironmentVariable("ACTIONS_RUNNER_CONTAINER_HOOK_TEMPLATE", "/nonexistent/extension.yaml");
            try
            {
                var prepare = manager.PrepareJobAsync(ec.Object, new List<ContainerInfo> { jobContainer });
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
            }
            finally
            {
                Environment.SetEnvironmentVariable("ACTIONS_RUNNER_POD_NAME", null);
                Environment.SetEnvironmentVariable("ACTIONS_RUNNER_CONTAINER_HOOK_TEMPLATE", null);
            }

            coreV1.Verify(c => c.CreateNamespacedPodWithHttpMessagesAsync(It.IsAny<V1Pod>(), "ns", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()), Times.Exactly(expectedCreates));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void GetJobSetName_UsesTheUniqueEndOfTheRunnerPodName()
        {
            var first = KubernetesManager.GetJobSetName("google-linux-x86-ct5lp-4tpu-x4-pool-1a2b3c4d");
            var second = KubernetesManager.GetJobSetName("google-linux-x86-ct5lp-4tpu-x4-pool-9f8e7d6c");

            Assert.Equal("jobset-pool-abc123", KubernetesManager.GetJobSetName("pool-abc123"));
            Assert.EndsWith("-1a2b3c4d", first);
            Assert.NotEqual(first, second);
            // JobSet names its pods <name>-workers-0-<index>-<5 chars>, which has to fit in 63 characters.
            Assert.Equal(37, first.Length);
        }

        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData(null, 1)]
        [InlineData("", 1)]
        [InlineData("abc", 1)]
        [InlineData("0", 1)]
        [InlineData("-4", 1)]
        [InlineData("1", 1)]
        [InlineData("4", 4)]
        public void ParseNumberOfHosts_IsSingleHostUnlessAboveOne(string value, int expected)
        {
            Assert.Equal(expected, KubernetesManager.ParseNumberOfHosts(value));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void BuildJobSet_SerializesWorkersOwnerAndPodTemplate()
        {
            var pod = new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = "not-used",
                    Labels = new Dictionary<string, string> { ["labeled-by"] = "cm-pool" },
                    Annotations = new Dictionary<string, string> { ["gke-gcsfuse/volumes"] = "true" }
                },
                Spec = new V1PodSpec
                {
                    RestartPolicy = "Never",
                    Containers = new List<V1Container>
                    {
                        new V1Container { Name = "job", Resources = new V1ResourceRequirements { Limits = new Dictionary<string, ResourceQuantity> { ["google.com/tpu"] = new ResourceQuantity("4") } } }
                    }
                }
            };
            var ownerRef = new V1OwnerReference { ApiVersion = "v1", Kind = "Pod", Name = "pool-abc123", Uid = "uid-1" };

            // Serialized the way the Kubernetes client sends it, because the JobSet has no typed model.
            using var json = JsonDocument.Parse(KubernetesJson.Serialize(KubernetesManager.BuildJobSet("jobset-pool-abc123", pod, 4, "pool-abc123", ownerRef)));
            var metadata = json.RootElement.GetProperty("metadata");
            var job = json.RootElement.GetProperty("spec").GetProperty("replicatedJobs")[0];
            var jobSpec = job.GetProperty("template").GetProperty("spec");
            var template = jobSpec.GetProperty("template");

            Assert.Equal("jobset.x-k8s.io/v1alpha2", json.RootElement.GetProperty("apiVersion").GetString());
            Assert.Equal("JobSet", json.RootElement.GetProperty("kind").GetString());
            Assert.Equal("jobset-pool-abc123", metadata.GetProperty("name").GetString());
            Assert.Equal("pool-abc123", metadata.GetProperty("labels").GetProperty("runner-pod").GetString());
            Assert.Equal("uid-1", metadata.GetProperty("ownerReferences")[0].GetProperty("uid").GetString());
            Assert.Equal("workers", job.GetProperty("name").GetString());
            Assert.Equal(4, jobSpec.GetProperty("parallelism").GetInt32());
            Assert.Equal(4, jobSpec.GetProperty("completions").GetInt32());
            Assert.Equal(0, jobSpec.GetProperty("backoffLimit").GetInt32());
            Assert.Equal("Indexed", jobSpec.GetProperty("completionMode").GetString());
            Assert.False(template.GetProperty("metadata").TryGetProperty("name", out _));
            Assert.Equal("pool-abc123", template.GetProperty("metadata").GetProperty("labels").GetProperty("runner-pod").GetString());
            Assert.Equal("cm-pool", template.GetProperty("metadata").GetProperty("labels").GetProperty("labeled-by").GetString());
            Assert.Equal("true", template.GetProperty("metadata").GetProperty("annotations").GetProperty("gke-gcsfuse/volumes").GetString());
            Assert.Equal("Never", template.GetProperty("spec").GetProperty("restartPolicy").GetString());
            Assert.Equal("4", template.GetProperty("spec").GetProperty("containers")[0].GetProperty("resources").GetProperty("limits").GetProperty("google.com/tpu").GetString());

            // The owner reference is the only cleanup path outside the runner, so there is no JobSet without one.
            Assert.Throws<ArgumentNullException>(() => KubernetesManager.BuildJobSet("jobset-pool-abc123", pod, 4, "pool-abc123", null));
        }

        private static readonly Expression<Func<ICustomObjectsOperations, Task<HttpOperationResponse<object>>>> CreateJobSetCall = c =>
            c.CreateNamespacedCustomObjectWithHttpMessagesAsync(It.IsAny<object>(), "jobset.x-k8s.io", "v1alpha2", "ns", "jobsets", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>());

        private static readonly Expression<Func<ICustomObjectsOperations, Task<HttpOperationResponse<object>>>> DeleteJobSetCall = c =>
            c.DeleteNamespacedCustomObjectWithHttpMessagesAsync("jobset.x-k8s.io", "v1alpha2", "ns", "jobsets", "jobset-pool-abc123", It.IsAny<V1DeleteOptions>(), It.IsAny<int?>(), It.IsAny<bool?>(), "Background", It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>());

        // Scenarios: "ok" (the pods show up on the second list), "missing-pod" (one host's pod never appears),
        // "failed-pod" (host 1 fails while the others are still pending), "no-runner-pod", and three create
        // failures: "forbidden" (RBAC), "denied" (a 403 from admission, not RBAC) and "not-installed" (404).
        // Every part of expectedError, split on '|', has to be in the error.
        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData("ok", null, 1, 0)]
        [InlineData("missing-pod", "has 2 of 3 pods|FailedCreate: exceeded quota", 1, 1)]
        [InlineData("failed-pod", "workers-0-1-abcde entered failed phase", 1, 1)]
        [InlineData("no-runner-pod", "could not be looked up", 0, 0)]
        [InlineData("forbidden", "create jobsets", 1, 0)]
        [InlineData("denied", "HttpOperationException", 1, 0)]
        [InlineData("not-installed", "is not installed", 1, 0)]
        public async Task PrepareJobAsync_MultiHostCreatesJobSetAndWaitsForEveryHost(string scenario, string expectedError, int expectedCreates, int expectedDeletes)
        {
            // Listed out of order on purpose: hosts are ordered by completion index, not by list position.
            var pods = new[] { 2, 0, 1 }.Take(scenario == "missing-pod" ? 2 : 3).Select(i => new V1Pod
            {
                Metadata = new V1ObjectMeta { Name = $"jobset-pool-abc123-workers-0-{i}-abcde", Annotations = new Dictionary<string, string> { ["batch.kubernetes.io/job-completion-index"] = i.ToString() } }
            }).ToList();

            var coreV1 = new Mock<ICoreV1Operations>();
            var customObjects = new Mock<ICustomObjectsOperations>();
            coreV1.Setup(c => c.ReadNamespacedPodWithHttpMessagesAsync("pool-abc123", "ns", It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
                .Returns(() => scenario == "no-runner-pod"
                    ? throw NotFound()
                    : Task.FromResult(new HttpOperationResponse<V1Pod> { Body = new V1Pod { Metadata = new V1ObjectMeta { Name = "pool-abc123", Uid = "uid-1" } } }));
            customObjects.Setup(CreateJobSetCall).Returns(() => scenario switch
            {
                "forbidden" => throw HttpError(HttpStatusCode.Forbidden, "jobsets.jobset.x-k8s.io is forbidden: User \"system:serviceaccount:ns:runner-serviceaccount\" cannot create resource \"jobsets\" in API group \"jobset.x-k8s.io\" in the namespace \"ns\""),
                "denied" => throw HttpError(HttpStatusCode.Forbidden, "admission webhook \"policy\" denied the request"),
                "not-installed" => throw NotFound(),
                _ => Task.FromResult(new HttpOperationResponse<object> { Body = new object() }),
            });
            customObjects.Setup(DeleteJobSetCall).ReturnsAsync(new HttpOperationResponse<object> { Body = new object() });
            var listCalls = 0;
            coreV1.Setup(c => c.ListNamespacedPodWithHttpMessagesAsync("ns", It.IsAny<bool?>(), It.IsAny<string>(), It.IsAny<string>(), "jobset.sigs.k8s.io/jobset-name=jobset-pool-abc123", It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<int?>(), It.IsAny<bool?>(), It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(new HttpOperationResponse<V1PodList> { Body = new V1PodList { Items = scenario == "ok" && listCalls++ == 0 ? new List<V1Pod>() : pods } }));
            coreV1.Setup(c => c.ListNamespacedEventWithHttpMessagesAsync("ns", It.IsAny<bool?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<int?>(), It.IsAny<bool?>(), It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HttpOperationResponse<Corev1EventList> { Body = new Corev1EventList { Items = new List<Corev1Event> { new Corev1Event { Type = "Warning", Reason = "FailedCreate", Message = "exceeded quota" } } } });
            coreV1.Setup(c => c.ReadNamespacedPodStatusWithHttpMessagesAsync(It.IsAny<string>(), "ns", It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
                .Returns((string name, string ns, bool? pretty, IReadOnlyDictionary<string, IReadOnlyList<string>> headers, CancellationToken token) =>
                {
                    var index = name.Split('-')[^2];
                    var phase = scenario != "failed-pod" ? "Running" : index == "1" ? "Failed" : "Pending";
                    return Task.FromResult(new HttpOperationResponse<V1Pod> { Body = new V1Pod { Status = new V1PodStatus { Phase = phase, PodIP = $"10.0.0.{index}" } } });
                });

            using var hc = new TestHostContext(this);
            var manager = CreateMultiHostManager(hc, coreV1, customObjects);
            manager.JobSetPodsCreatedTimeout = scenario == "missing-pod" ? TimeSpan.Zero : TimeSpan.FromSeconds(30);
            // The pending hosts in "failed-pod" have to yield between polls for the failing host to be seen.
            manager.PollInterval = scenario == "failed-pod" ? TimeSpan.FromMilliseconds(1) : TimeSpan.Zero;
            var jobContainer = new ContainerInfo { ContainerImage = "image", IsJobContainer = true };

            await RunWithHostsAsync("3", async () =>
            {
                var prepare = manager.PrepareJobAsync(CreateExecutionContext().Object, new List<ContainerInfo> { jobContainer });
                if (expectedError == null)
                {
                    await prepare;
                    Assert.Equal(new[] { "10.0.0.0", "10.0.0.1", "10.0.0.2" }, jobContainer.WorkerIPs);
                    Assert.Equal("10.0.0.0", jobContainer.ContainerIP);
                    Assert.Equal("jobset-pool-abc123", jobContainer.ContainerId);

                    // What was sent has to be a JobSet for all three hosts, owned by the runner pod.
                    using var body = JsonDocument.Parse(KubernetesJson.Serialize(customObjects.Invocations.Single(i => i.Method.Name.StartsWith("Create")).Arguments[0]));
                    Assert.Equal(3, body.RootElement.GetProperty("spec").GetProperty("replicatedJobs")[0].GetProperty("template").GetProperty("spec").GetProperty("parallelism").GetInt32());
                    Assert.Equal("uid-1", body.RootElement.GetProperty("metadata").GetProperty("ownerReferences")[0].GetProperty("uid").GetString());
                }
                else
                {
                    // The time limit turns a wait that never stops into a failure instead of a hung test run.
                    var ex = await Assert.ThrowsAnyAsync<Exception>(() => prepare.WaitAsync(TimeSpan.FromSeconds(30)));
                    Assert.All(expectedError.Split('|'), part => Assert.Contains(part, ex.Message));
                }
            });

            customObjects.Verify(CreateJobSetCall, Times.Exactly(expectedCreates));
            customObjects.Verify(DeleteJobSetCall, Times.Exactly(expectedDeletes));
        }

        // Without a container id, cleanup still has to work, because prepare can fail before setting any state.
        // With one, it must not go on to delete a single workflow pod as well.
        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData(false, null)]
        [InlineData(true, "jobset-pool-abc123")]
        public async Task CleanupJobAsync_MultiHostDeletesJobSetAndTreatsNotFoundAsDone(bool alreadyGone, string containerId)
        {
            var customObjects = new Mock<ICustomObjectsOperations>();
            customObjects.Setup(DeleteJobSetCall)
                .Returns(() => alreadyGone ? throw NotFound() : Task.FromResult(new HttpOperationResponse<object> { Body = new object() }));
            using var hc = new TestHostContext(this);
            var manager = CreateMultiHostManager(hc, new Mock<ICoreV1Operations>(), customObjects);
            var ec = CreateExecutionContext();

            await RunWithHostsAsync("3", () => manager.CleanupJobAsync(ec.Object, new List<ContainerInfo> { new ContainerInfo { IsJobContainer = true, ContainerId = containerId } }));

            customObjects.Verify(DeleteJobSetCall, Times.Once);
            ec.Verify(x => x.AddIssue(It.IsAny<Issue>(), It.IsAny<ExecutionContextLogOptions>()), Times.Never);
        }

        private static KubernetesManager CreateMultiHostManager(TestHostContext hc, Mock<ICoreV1Operations> coreV1, Mock<ICustomObjectsOperations> customObjects)
        {
            var client = new Mock<IKubernetes>();
            client.Setup(c => c.CoreV1).Returns(coreV1.Object);
            client.Setup(c => c.CustomObjects).Returns(customObjects.Object);
            var manager = new KubernetesManager { PollInterval = TimeSpan.Zero, JobSetPodsCreatedTimeout = TimeSpan.Zero };
            manager.Initialize(hc);
            manager.SetK8sClient(client.Object, "ns");
            return manager;
        }

        private static Mock<IExecutionContext> CreateExecutionContext()
        {
            var ec = new Mock<IExecutionContext>();
            ec.Setup(x => x.Global).Returns(new GlobalContext());
            ec.Setup(x => x.JobContext).Returns(new JobContext());
            ec.Setup(x => x.CancellationToken).Returns(CancellationToken.None);
            return ec;
        }

        private static async Task RunWithHostsAsync(string numberOfHosts, Func<Task> body)
        {
            Environment.SetEnvironmentVariable("ACTIONS_RUNNER_POD_NAME", "pool-abc123");
            Environment.SetEnvironmentVariable("ACTIONS_RUNNER_NUMBER_OF_HOSTS", numberOfHosts);
            Environment.SetEnvironmentVariable("ACTIONS_RUNNER_CONTAINER_HOOK_TEMPLATE", "/nonexistent/extension.yaml");
            try
            {
                await body();
            }
            finally
            {
                Environment.SetEnvironmentVariable("ACTIONS_RUNNER_POD_NAME", null);
                Environment.SetEnvironmentVariable("ACTIONS_RUNNER_NUMBER_OF_HOSTS", null);
                Environment.SetEnvironmentVariable("ACTIONS_RUNNER_CONTAINER_HOOK_TEMPLATE", null);
            }
        }

        private static HttpOperationException NotFound()
        {
            return HttpError(HttpStatusCode.NotFound);
        }

        private static HttpOperationException HttpError(HttpStatusCode statusCode, string content = "")
        {
            return new HttpOperationException { Response = new HttpResponseMessageWrapper(new HttpResponseMessage(statusCode), content) };
        }
    }
}
