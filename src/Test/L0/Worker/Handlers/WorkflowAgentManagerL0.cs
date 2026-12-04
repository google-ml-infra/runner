using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitHub.Runner.Worker;
using GitHub.Runner.Worker.Container;
using GitHub.Runner.Worker.Handlers;
using GitHub.Runner.Worker.Protos;
using Moq;
using Xunit;

namespace GitHub.Runner.Common.Tests.Worker.Handlers
{
    public sealed class WorkflowAgentManagerL0
    {
        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task SyncFileToWorkflowPodAsync_ReturnsEarlyWhenNoSharedVolumeDisabled()
        {
            using (var hostContext = new TestHostContext(this))
            {
                var manager = new WorkflowAgentManager();
                manager.Initialize(hostContext);

                var ec = new Mock<IExecutionContext>();
                await manager.SyncFileToWorkflowPodAsync(ec.Object, "somepath");
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task SyncDirectoryToWorkflowPodAsync_ReturnsEarlyWhenNoSharedVolumeDisabled()
        {
            using (var hostContext = new TestHostContext(this))
            {
                var manager = new WorkflowAgentManager();
                manager.Initialize(hostContext);

                var ec = new Mock<IExecutionContext>();
                await manager.SyncDirectoryToWorkflowPodAsync(ec.Object, "somedir");
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void InitializeFileCommand_ReturnsEarlyWhenNoSharedVolumeDisabled()
        {
            using (var hostContext = new TestHostContext(this))
            {
                var manager = new WorkflowAgentManager();
                manager.Initialize(hostContext);

                var ec = new Mock<IExecutionContext>();
                manager.InitializeFileCommand(ec.Object, null, "somepath", "context");
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task SyncFileCommandsFromWorkflowPodAsync_ReturnsEarlyWhenNoSharedVolumeDisabled()
        {
            using (var hostContext = new TestHostContext(this))
            {
                var manager = new WorkflowAgentManager();
                manager.Initialize(hostContext);

                var ec = new Mock<IExecutionContext>();
                await manager.SyncFileCommandsFromWorkflowPodAsync(ec.Object, null, "dir", "suffix", null);
            }
        }

        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData("/w/repo/repo/ci_connection/", "/w/repo/repo")]
        [InlineData("/w/repo/repo/ci_connection", "/w/repo/repo")]
        [InlineData("/w/repo/repo/ci_connection//", "/w/repo/repo")]
        [InlineData("/w/repo/repo/./ci_connection/", "/w/repo/repo")]
        [InlineData("/w/repo/repo/a/b/", "/w/repo/repo/a")]
        public void GetHostExtractionDirectory_HandlesTrailingSlashes(string input, string expected)
        {
            Assert.Equal(Path.GetFullPath(expected), WorkflowAgentManager.GetHostExtractionDirectory(input));
        }

        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData("/w/_actions", "/w/_actions/anchore/sbom-action/e22c38/download-syft", "/w/_actions/anchore/sbom-action/e22c38")]
        [InlineData("/w/_actions/", "/w/_actions/anchore/sbom-action/e22c38/download-syft/", "/w/_actions/anchore/sbom-action/e22c38")]
        [InlineData("/w/_actions", "/w/_actions/owner/repo/ref/nested/sub/path", "/w/_actions/owner/repo/ref")]
        [InlineData("/w/_actions", "/w/_actions/actions/checkout/v4", "/w/_actions/actions/checkout/v4")]
        [InlineData("/w/_actions", "/w/_actions/actions/checkout/v4/", "/w/_actions/actions/checkout/v4")]
        [InlineData("/w/_actions", "/w/repo/repo/local-action", "/w/repo/repo/local-action")]
        [InlineData("/w/_actions", "/w/_actions_other/owner/repo/ref/sub", "/w/_actions_other/owner/repo/ref/sub")]
        public void GetDirectoryToSync_ResolvesActionRepoRoot(string actionsDir, string input, string expected)
        {
            Assert.Equal(Path.GetFullPath(expected), WorkflowAgentManager.GetDirectoryToSync(actionsDir, input));
        }

        // Each host is "wait" (runs until it is stopped), "throw", "cancel" (cancels the job, then waits), or
        // the exit code it returns right away.
        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData("0,0,0", 0, -1, null)]
        [InlineData("wait,wait,3", 3, 2, null)]
        [InlineData("1,wait,wait", 1, 0, null)]
        [InlineData("wait,throw,wait", 0, 0, "host 1 broke")]
        [InlineData("wait,cancel", 0, 0, "canceled")]
        public async Task RunOnAllHostsAsync_StopsTheOtherHostsWhenOneFails(string hosts, int expectedExitCode, int expectedFailedHost, string expectedError)
        {
            var scripts = hosts.Split(',');
            var stopped = 0;
            using var job = new CancellationTokenSource();
            Func<int, CancellationToken, Task<int>> runOnHost = async (host, token) =>
            {
                await Task.Yield();
                if (scripts[host] == "throw")
                {
                    throw new InvalidOperationException($"host {host} broke");
                }
                if (scripts[host] == "wait" || scripts[host] == "cancel")
                {
                    if (scripts[host] == "cancel")
                    {
                        job.Cancel();
                    }
                    try
                    {
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Increment(ref stopped);
                        throw;
                    }
                }
                return int.Parse(scripts[host]);
            };

            // The time limit turns a host that is never stopped into a failure instead of a hung test run.
            var run = WorkflowAgentManager.RunOnAllHostsAsync(scripts.Length, runOnHost, job.Token).WaitAsync(TimeSpan.FromSeconds(30));
            if (expectedError == null)
            {
                Assert.Equal((expectedExitCode, expectedFailedHost), await run);
            }
            else if (expectedError == "canceled")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            }
            else
            {
                var ex = await Assert.ThrowsAnyAsync<Exception>(() => run);
                Assert.Contains(expectedError, ex.Message);
            }

            // Every host that was still running has been stopped by the time the call returns.
            Assert.Equal(scripts.Count(s => s == "wait" || s == "cancel"), stopped);
        }

        // Hosts are scripted as above. Each one first prints a line to stdout and a line to stderr. In the
        // expected log, "out:" and "err:" lines went through the step's output handling and "log:" lines were
        // written straight to the job log. An expected exit code of -1 means the call throws.
        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        // A single-host job is untouched: its one host streams live and nothing else is shown.
        [InlineData("0", 0, "out:stdout of host 0|err:stderr of host 0")]
        [InlineData("7", 7, "out:stdout of host 0|err:stderr of host 0")]
        // Every host passes: host 0 is live, then the others, each in a group, through the same output handling.
        [InlineData("0,0,0", 0, "out:stdout of host 0|err:stderr of host 0|log:##[group]Output from host 1|out:stdout of host 1|out:stderr of host 1|log:##[endgroup]|log:##[group]Output from host 2|out:stdout of host 2|out:stderr of host 2|log:##[endgroup]")]
        // Host 1 fails while the others are still running: the step ends with its exit code, and its output is not folded away.
        [InlineData("wait,3,wait", 3, "out:stdout of host 0|err:stderr of host 0|log:Host 1 exited with code 3. Hosts that were still running the step were stopped.|log:Output from host 1:|out:stdout of host 1|out:stderr of host 1|log:##[group]Output from host 2|out:stdout of host 2|out:stderr of host 2|log:##[endgroup]")]
        // The call to host 1 breaks: that is logged once, with the host, and the other hosts' output is still shown.
        [InlineData("wait,throw,0", -1, "out:stdout of host 0|err:stderr of host 0|log:Host 1 could not run the step: host 1 broke|log:##[group]Output from host 1|out:stdout of host 1|out:stderr of host 1|log:##[endgroup]|log:##[group]Output from host 2|out:stdout of host 2|out:stderr of host 2|log:##[endgroup]")]
        public async Task ExecuteAsync_RunsTheStepOnEveryHost(string hosts, int expectedExitCode, string expectedLog)
        {
            var scripts = hosts.Split(',');
            using var hostContext = new TestHostContext(this);
            var (manager, ec, container, log) = CreateFakeAgent(hostContext, scripts.Length);
            manager.OnExecute = async (ip, onOutput, onError, token) =>
            {
                var host = int.Parse(ip.Split('.').Last());
                // Host 0 is live: its output is already in the log when the next host starts.
                Assert.True(host == 0 || log.Contains("out:stdout of host 0"));
                onOutput($"stdout of host {host}");
                onError($"stderr of host {host}");
                if (scripts[host] == "throw")
                {
                    throw new InvalidOperationException($"host {host} broke");
                }
                if (scripts[host] == "wait")
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                return int.Parse(scripts[host]);
            };

            var run = manager.ExecuteAsync(ec.Object, container, "/", "sh", "-c true", new Dictionary<string, string> { ["k"] = "v" }, null, null,
                line => log.Add($"out:{line}"), line => log.Add($"err:{line}"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            if (expectedExitCode < 0)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => run);
            }
            else
            {
                Assert.Equal(expectedExitCode, await run);
            }

            Assert.Equal(expectedLog, string.Join("|", log));
            // Every host was asked to run the same thing.
            Assert.Equal(Enumerable.Range(0, scripts.Length).Select(host => $"10.0.0.{host}"), manager.Requests.Select(r => r.IP).OrderBy(ip => ip));
            Assert.All(manager.Requests, r => Assert.Equal(("sh", "-c true", "v"), (r.Request.Command, r.Request.Arguments, r.Request.Environment["k"])));
            // The other hosts' output is kept in files while the step runs, and they are gone afterwards.
            Assert.Empty(Directory.GetFiles(hostContext.GetDirectory(WellKnownDirectory.Temp)));
        }

        // What is kept from the other hosts has not been through the secret masker, and the step can have
        // command processing switched off (::stop-commands::), so ::add-mask:: in it must not depend on that.
        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task ExecuteAsync_MasksKeptOutputAndNeverLeavesItBehind()
        {
            using var hostContext = new TestHostContext(this);
            var (manager, ec, container, log) = CreateFakeAgent(hostContext, 3);
            manager.OnExecute = (ip, onOutput, onError, token) =>
            {
                if (ip != "10.0.0.0")
                {
                    onOutput($"::add-mask::token-of-{ip}");
                    onOutput($"using token-of-{ip} and token-of-10.0.0.2");
                }
                return Task.FromResult(0);
            };

            // This output handling processes no commands, and it breaks on host 1's second line.
            Action<string> onOutput = line =>
            {
                log.Add($"out:{hostContext.SecretMasker.MaskSecrets(line)}");
                if (line.StartsWith("using token-of-10.0.0.1"))
                {
                    throw new IOException("the log is gone");
                }
            };
            await manager.ExecuteAsync(ec.Object, container, "/", "sh", "-c true", null, null, null, onOutput, line => { }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            // Host 2's mask already applies while host 1 is shown, host 1's group is closed, and host 2 is still shown.
            Assert.Equal("log:##[group]Output from host 1|out:::add-mask::***|out:using *** and ***|log:##[endgroup]|log:##[group]Output from host 2|out:::add-mask::***|out:using *** and ***|log:##[endgroup]", string.Join("|", log));
            Assert.Empty(Directory.GetFiles(hostContext.GetDirectory(WellKnownDirectory.Temp)));
        }

        // The runner only reads from the first host, so the tar and rm it runs in the pod to copy a local
        // action back must not go to the others.
        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task SyncDirectoryFromWorkflowPodAsync_OnlyTouchesTheFirstHost()
        {
            using var hostContext = new TestHostContext(this);
            var (manager, ec, _, _) = CreateFakeAgent(hostContext, 3);
            manager.OnExecute = (ip, onOutput, onError, token) => Task.FromResult(0);
            var directory = Path.Combine(hostContext.GetDirectory(WellKnownDirectory.Work), "local-action");

            Environment.SetEnvironmentVariable("ACTIONS_RUNNER_NO_SHARED_VOLUME", "true");
            try
            {
                // The fake has no tarball to hand back, so the read fails after tar and before rm.
                await Assert.ThrowsAsync<IOException>(() => manager.SyncDirectoryFromWorkflowPodAsync(ec.Object, directory));
            }
            finally
            {
                Environment.SetEnvironmentVariable("ACTIONS_RUNNER_NO_SHARED_VOLUME", null);
            }

            Assert.Equal(new[] { ("10.0.0.0", "tar"), ("10.0.0.0", "rm") }, manager.Requests.Select(r => (r.IP, r.Request.Command)));
        }

        // Each host has its own disk, so everything the runner writes to the workflow pod has to reach all of them.
        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [InlineData("file", 3, null)]
        [InlineData("directory", 3, null)]
        [InlineData("payload", 3, null)]
        [InlineData("file-command", 3, null)]
        [InlineData("file", 1, null)]
        [InlineData("file", 3, "10.0.0.2")]
        public async Task WritesToTheWorkflowPod_ReachEveryHost(string kind, int hostCount, string failingHost)
        {
            using var hostContext = new TestHostContext(this);
            var (manager, ec, container, _) = CreateFakeAgent(hostContext, hostCount);
            manager.FailWritesTo = failingHost;
            var file = Path.Combine(hostContext.GetDirectory(WellKnownDirectory.Work), "script.sh");
            File.WriteAllText(file, "echo hi");
            var actionDirectory = Path.Combine(hostContext.GetDirectory(WellKnownDirectory.Actions), "owner", "repo", "ref");
            Directory.CreateDirectory(actionDirectory);
            File.WriteAllText(Path.Combine(actionDirectory, "action.yml"), "name: test");

            Environment.SetEnvironmentVariable("ACTIONS_RUNNER_NO_SHARED_VOLUME", "true");
            try
            {
                Func<Task> write = kind switch
                {
                    "file" => () => manager.SyncFileToWorkflowPodAsync(ec.Object, file),
                    "directory" => () => manager.SyncDirectoryToWorkflowPodAsync(ec.Object, actionDirectory),
                    "payload" => () => manager.SyncWebhookPayloadAsync(ec.Object, file, "{}"),
                    _ => () => { manager.InitializeFileCommand(ec.Object, container, file, "GITHUB_ENV"); return Task.CompletedTask; },
                };
                if (failingHost != null)
                {
                    await Assert.ThrowsAsync<IOException>(write);
                    return;
                }
                await write();
            }
            finally
            {
                Environment.SetEnvironmentVariable("ACTIONS_RUNNER_NO_SHARED_VOLUME", null);
            }

            // One write per host, and every host got the same path and the whole content.
            Assert.Equal(Enumerable.Range(0, hostCount).Select(host => $"10.0.0.{host}"), manager.Writes.Select(w => w.IP).OrderBy(ip => ip));
            var (path, length, extractTar) = Assert.Single(manager.Writes.Select(w => (w.Path, w.Length, w.ExtractTar)).Distinct());
            Assert.Equal(kind == "directory", extractTar);
            Assert.Equal(kind == "payload" ? "/github/workflow/script.sh" : kind == "directory" ? actionDirectory : file, path);
            Assert.Equal(kind == "file-command", length == 0);
        }

        // A manager with the gRPC calls replaced, on a job with `hostCount` hosts at 10.0.0.0, 10.0.0.1, and so on.
        private static (FakeAgent Manager, Mock<IExecutionContext> Context, ContainerInfo Container, List<string> Log) CreateFakeAgent(TestHostContext hostContext, int hostCount)
        {
            Directory.CreateDirectory(hostContext.GetDirectory(WellKnownDirectory.Temp));
            var ips = Enumerable.Range(0, hostCount).Select(host => $"10.0.0.{host}").ToList();
            var container = new ContainerInfo { ContainerIP = ips[0], WorkerIPs = hostCount > 1 ? ips : null };
            var log = new List<string>();
            var ec = new Mock<IExecutionContext>();
            ec.Setup(x => x.Global).Returns(new GlobalContext { Container = container });
            ec.Setup(x => x.Write(It.IsAny<string>(), It.IsAny<string>())).Callback<string, string>((tag, message) => log.Add($"log:{message}"));
            var manager = new FakeAgent();
            manager.Initialize(hostContext);
            return (manager, ec, container, log);
        }

        private sealed class FakeAgent : WorkflowAgentManager
        {
            public List<(string IP, string Path, long Length, bool ExtractTar)> Writes { get; } = new();
            public List<(string IP, ExecuteRequest Request)> Requests { get; } = new();
            public string FailWritesTo { get; set; }
            public Func<string, Action<string>, Action<string>, CancellationToken, Task<int>> OnExecute { get; set; }

            public override async Task WriteFileAsync(string podIP, string path, Stream content, bool extractTar = false)
            {
                if (podIP == FailWritesTo)
                {
                    throw new IOException($"write to {podIP} failed");
                }
                using var received = new MemoryStream();
                await content.CopyToAsync(received);
                lock (Writes)
                {
                    Writes.Add((podIP, path, received.Length, extractTar));
                }
            }

            public override Task ReadFileAsync(string podIP, string path, Stream outputStream)
            {
                throw new IOException($"nothing to read from {podIP}");
            }

            internal override Task<int> ExecuteOnHostAsync(string podIP, ExecuteRequest request, Action<string> onOutput, Action<string> onError, CancellationToken cancellationToken)
            {
                lock (Requests)
                {
                    Requests.Add((podIP, request));
                }
                return OnExecute(podIP, onOutput, onError, cancellationToken);
            }
        }
    }
}
