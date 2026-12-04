using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitHub.Runner.Common;
using GitHub.Runner.Worker;
using GitHub.Runner.Worker.Container;
using GitHub.Runner.Worker.Protos;
using Grpc.Core;
using Grpc.Net.Client;

namespace GitHub.Runner.Worker.Handlers
{
    public class WorkflowAgentManager : RunnerService, IWorkflowAgentManager
    {
        private const string CertsDirectory = "/etc/certs";
        private const string CaCertPath = "/etc/certs/ca.crt";
        private const string ClientCertPath = "/etc/certs/client.crt";
        private const string ClientKeyPath = "/etc/certs/client.key";
        private const int ChunkSize = 64 * 1024;

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _syncedDirectories = new(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, GrpcChannel> _channels = new(StringComparer.OrdinalIgnoreCase);
        private System.Security.Cryptography.X509Certificates.X509Certificate2 _clientCert;
        private System.Security.Cryptography.X509Certificates.X509Certificate2 _caCert;
        private readonly object _certLock = new object();

        private WorkflowAgent.WorkflowAgentClient GetGrpcClient(string podIP)
        {
            var channel = _channels.GetOrAdd(podIP, CreateGrpcChannel);
            return new WorkflowAgent.WorkflowAgentClient(channel);
        }

        private GrpcChannel CreateGrpcChannel(string ip)
        {
            var agentPort = Environment.GetEnvironmentVariable("ACTIONS_RUNNER_WORKFLOW_AGENT_PORT") ?? "50051";

            EnsureCertificatesLoaded();

            var handler = new SocketsHttpHandler
            {
                KeepAlivePingDelay = TimeSpan.FromSeconds(30),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(120),
                KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always
            };

            try
            {
                var targetHost = Environment.GetEnvironmentVariable("ACTIONS_RUNNER_POD_NAME")?.Replace("runner-", "workflow-agent-") ?? "workflow-agent";
                handler.SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                {
                    TargetHost = targetHost,
                    ClientCertificates = new System.Security.Cryptography.X509Certificates.X509Certificate2Collection { _clientCert },
                    RemoteCertificateValidationCallback = ValidateServerCertificate
                };

                return GrpcChannel.ForAddress($"https://{ip}:{agentPort}", new GrpcChannelOptions
                {
                    HttpHandler = handler
                });
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to initialize secure mTLS connection: {ex.Message}", ex);
            }
        }

        private void EnsureCertificatesLoaded()
        {
            if (!Directory.Exists(CertsDirectory) || !File.Exists(CaCertPath) || !File.Exists(ClientCertPath) || !File.Exists(ClientKeyPath))
            {
                throw new InvalidOperationException($"mTLS certificates not found in '{CertsDirectory}'. Transport encryption is strictly required.");
            }

            lock (_certLock)
            {
                if (_clientCert == null)
                {
                    _clientCert = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(
                        ClientCertPath,
                        ClientKeyPath
                    );
                }
                if (_caCert == null)
                {
                    _caCert = new System.Security.Cryptography.X509Certificates.X509Certificate2(CaCertPath);
                }
            }
        }

        private bool ValidateServerCertificate(object sender, System.Security.Cryptography.X509Certificates.X509Certificate certificate, System.Security.Cryptography.X509Certificates.X509Chain chain, System.Net.Security.SslPolicyErrors errors)
        {
            if (certificate == null)
            {
                Trace.Info("mTLS server certificate verification failed: server certificate is null.");
                return false;
            }

            Trace.Info($"mTLS validating server certificate '{certificate.Subject}' against CA '{_caCert.Subject}'...");
            var chainPolicy = new System.Security.Cryptography.X509Certificates.X509ChainPolicy
            {
                RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                VerificationFlags = System.Security.Cryptography.X509Certificates.X509VerificationFlags.AllowUnknownCertificateAuthority
            };
            chainPolicy.ExtraStore.Add(_caCert);

            using (var x509Chain = new System.Security.Cryptography.X509Certificates.X509Chain { ChainPolicy = chainPolicy })
            using (var targetCert = new System.Security.Cryptography.X509Certificates.X509Certificate2(certificate))
            {
                bool isValid = x509Chain.Build(targetCert);
                if (!isValid)
                {
                    Trace.Info("mTLS server certificate verification failed: X509Chain build failed.");
                    return false;
                }

                foreach (var element in x509Chain.ChainElements)
                {
                    if (element.Certificate.Thumbprint == _caCert.Thumbprint)
                    {
                        Trace.Info("mTLS server certificate verification succeeded: resolved to trusted CA.");
                        return true;
                    }
                }
                Trace.Info("mTLS server certificate verification failed: certificate chain did not resolve to the trusted CA.");
                return false;
            }
        }

        private Metadata GetHeaders()
        {
            var headers = new Metadata();
            var token = Environment.GetEnvironmentVariable(Constants.Variables.Actions.SecurityToken);
            if (string.IsNullOrEmpty(token) && File.Exists("/etc/certs/token"))
            {
                token = File.ReadAllText("/etc/certs/token").Trim();
            }
            if (!string.IsNullOrEmpty(token))
            {
                headers.Add("x-actions-runner-token", token);
            }
            return headers;
        }

        public virtual async Task WriteFileAsync(string podIP, string path, Stream content, bool extractTar = false)
        {
            var client = GetGrpcClient(podIP);
            using (var call = client.WriteFile(headers: GetHeaders()))
            {
                try
                {
                    await call.RequestStream.WriteAsync(new WriteFileRequest { Path = path, ExtractTar = extractTar });

                    var buffer = new byte[ChunkSize];
                    int bytesRead;
                    while ((bytesRead = await content.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        await call.RequestStream.WriteAsync(new WriteFileRequest { Chunk = Google.Protobuf.ByteString.CopyFrom(buffer, 0, bytesRead) });
                    }

                    await call.RequestStream.CompleteAsync();
                }
                catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.OK)
                {
                    // Server finished processing early (e.g. tar extraction reached EOF marker) and closed stream with OK status.
                }

                var response = await call.ResponseAsync;
                if (response == null || !response.Success)
                {
                    throw new InvalidOperationException("WriteFile failed: server returned success = false");
                }
            }
        }

        public virtual async Task ReadFileAsync(string podIP, string path, Stream outputStream)
        {
            var client = GetGrpcClient(podIP);
            var request = new ReadFileRequest
            {
                Path = path
            };
            using (var call = client.ReadFile(request, headers: GetHeaders()))
            {
                while (await call.ResponseStream.MoveNext(default))
                {
                    var chunk = call.ResponseStream.Current.Chunk;
                    if (chunk != null)
                    {
                        chunk.WriteTo(outputStream);
                    }
                }
            }
        }

        public async Task<int> ExecuteAsync(
            IExecutionContext context,
            ContainerInfo container,
            string workingDirectory,
            string fileName,
            string arguments,
            IDictionary<string, string> environment,
            string standardInInput,
            string prependPath,
            Action<string> onOutput,
            Action<string> onError,
            CancellationToken cancellationToken)
        {
            var hostIPs = GetHostIPs(container);
            if (hostIPs.Count == 0)
            {
                throw new InvalidOperationException("Workflow pod IP is not available.");
            }
            context.Debug($"Resolved workflow pod IP: {string.Join(", ", hostIPs)}");

            var request = BuildExecuteRequest(workingDirectory, fileName, arguments, environment, standardInInput, prependPath);
            if (hostIPs.Count == 1)
            {
                return await ExecuteOnHostAsync(hostIPs[0], request, onOutput, onError, cancellationToken);
            }
            return await ExecuteOnAllHostsAsync(context, hostIPs, request, onOutput, onError, cancellationToken);
        }

        // The IPs of every host of the job: WorkerIPs for a multi-host job, otherwise just the workflow pod.
        internal static IReadOnlyList<string> GetHostIPs(ContainerInfo container)
        {
            if (container?.WorkerIPs?.Count > 0)
            {
                return container.WorkerIPs;
            }
            return string.IsNullOrEmpty(container?.ContainerIP) ? Array.Empty<string>() : new[] { container.ContainerIP };
        }

        private static ExecuteRequest BuildExecuteRequest(string workingDirectory, string fileName, string arguments, IDictionary<string, string> environment = null, string standardInInput = null, string prependPath = null)
        {
            var request = new ExecuteRequest
            {
                Command = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                Stdin = standardInInput ?? string.Empty,
                PrependPath = prependPath ?? string.Empty
            };

            foreach (var env in environment ?? new Dictionary<string, string>())
            {
                // Protobuf MapField throws ArgumentNullException if null values are inserted.
                request.Environment.Add(env.Key, env.Value ?? string.Empty);
            }
            return request;
        }

        // Multi-host: runs the step on every host at once. The first host streams live through the step's
        // callbacks. The other hosts' output is kept in a file each and shown when the step ends, through the
        // same callbacks, so workflow commands in it (::add-mask:: in particular) are handled like the first
        // host's. This is what runner-container-hooks does.
        private async Task<int> ExecuteOnAllHostsAsync(IExecutionContext context, IReadOnlyList<string> hostIPs, ExecuteRequest request, Action<string> onOutput, Action<string> onError, CancellationToken cancellationToken)
        {
            var tempDirectory = HostContext.GetDirectory(WellKnownDirectory.Temp);
            var outputFiles = hostIPs.Select(ip => Path.Combine(tempDirectory, $"{Guid.NewGuid():N}.log")).ToList();
            var failedHost = -1;
            try
            {
                int exitCode;
                (exitCode, failedHost) = await RunOnAllHostsAsync(hostIPs.Count, async (host, token) =>
                {
                    try
                    {
                        if (host == 0)
                        {
                            return await ExecuteOnHostAsync(hostIPs[0], request, onOutput, onError, token);
                        }

                        using (var kept = new StreamWriter(outputFiles[host]))
                        {
                            return await ExecuteOnHostAsync(hostIPs[host], request, kept.WriteLine, kept.WriteLine, token);
                        }
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        context.Output($"Host {host} could not run the step: {ex.Message}");
                        throw;
                    }
                }, cancellationToken);

                if (failedHost >= 0)
                {
                    context.Output($"Host {failedHost} exited with code {exitCode}. Hosts that were still running the step were stopped.");
                }
                return exitCode;
            }
            finally
            {
                // Every host's masks are registered before any kept output is shown.
                var masked = Enumerable.Range(1, hostIPs.Count - 1).Where(host => RegisterKeptMasks(context, host, outputFiles[host])).ToList();
                for (var host = 1; host < hostIPs.Count; host++)
                {
                    ShowKeptOutput(context, host, outputFiles[host], onOutput, grouped: host != failedHost, show: masked.Contains(host));
                }
            }
        }

        // Runs a step on every host of a multi-host job. It passes only if every host exits with 0. As soon as
        // one host fails, the others are stopped and the step fails with that host's exit code, like
        // runner-container-hooks. Returns the exit code and the host that failed (-1 if none did).
        internal static async Task<(int ExitCode, int FailedHost)> RunOnAllHostsAsync(int hostCount, Func<int, CancellationToken, Task<int>> runOnHost, CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var hosts = Enumerable.Range(0, hostCount).Select(host => runOnHost(host, cts.Token)).ToList();
            var running = new List<Task<int>>(hosts);
            try
            {
                while (running.Count > 0)
                {
                    var finished = await Task.WhenAny(running);
                    running.Remove(finished);
                    var exitCode = await finished;
                    if (exitCode != 0)
                    {
                        return (exitCode, hosts.IndexOf(finished));
                    }
                }
                return (0, -1);
            }
            finally
            {
                // Hosts are only still running here if one failed or the job was cancelled. Stop them, and wait
                // until they have, so nothing is still writing their output when the caller shows it.
                cts.Cancel();
                try
                {
                    await Task.WhenAll(running);
                }
                catch
                {
                    // They were stopped on purpose; how each one ended doesn't matter.
                }
            }
        }

        private static readonly HashSet<string> _addMaskCommand = new(StringComparer.OrdinalIgnoreCase) { "add-mask" };

        // Registers the ::add-mask:: values in a host's kept output. Showing the output does that too, but not
        // while the step has command processing switched off (::stop-commands::), and that state carries over
        // from the first host's output. The line would then be printed as it is, value included. Returns false
        // if the output could not be read, in which case it must not be shown.
        private bool RegisterKeptMasks(IExecutionContext context, int host, string outputFile)
        {
            try
            {
                if (!File.Exists(outputFile))
                {
                    return true;
                }
                foreach (var line in File.ReadLines(outputFile))
                {
                    if ((ActionCommand.TryParseV2(line, _addMaskCommand, out var command) || ActionCommand.TryParse(line, _addMaskCommand, out command))
                        && !string.IsNullOrWhiteSpace(command.Data))
                    {
                        // The same values AddMaskCommandExtension registers.
                        HostContext.SecretMasker.AddValue(command.Data);
                        foreach (var item in command.Data.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            HostContext.SecretMasker.AddValue(item);
                        }
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                context.Warning($"The output of host {host} is not shown because its masks could not be read: {ex.Message}");
                return false;
            }
        }

        // Shows the output kept from one host (unless `show` is off) and deletes the file. This runs while the
        // step's result or an exception is on its way out, so it never throws.
        private void ShowKeptOutput(IExecutionContext context, int host, string outputFile, Action<string> onOutput, bool grouped, bool show)
        {
            var groupOpen = false;
            try
            {
                if (show && File.Exists(outputFile) && new FileInfo(outputFile).Length > 0)
                {
                    context.Output(grouped ? $"##[group]Output from host {host}" : $"Output from host {host}:");
                    groupOpen = grouped;
                    foreach (var line in File.ReadLines(outputFile))
                    {
                        onOutput?.Invoke(line);
                    }
                }
            }
            catch (Exception ex)
            {
                context.Warning($"Failed to show the output of host {host}: {ex.Message}");
            }
            finally
            {
                // The file has not been through the secret masker, so it must not stay behind.
                try
                {
                    File.Delete(outputFile);
                }
                catch (Exception ex)
                {
                    context.Warning($"Failed to delete the kept output of host {host}: {ex.Message}");
                }
                if (groupOpen)
                {
                    context.Output("##[endgroup]");
                }
            }
        }

        // Runs the command on one host, passing its output to the callbacks, and returns its exit code.
        internal virtual async Task<int> ExecuteOnHostAsync(string podIP, ExecuteRequest request, Action<string> onOutput, Action<string> onError, CancellationToken cancellationToken)
        {
            var client = GetGrpcClient(podIP);
            using (var call = client.Execute(request, headers: GetHeaders(), cancellationToken: cancellationToken))
            {
                while (await call.ResponseStream.MoveNext(cancellationToken))
                {
                    var response = call.ResponseStream.Current;
                    if (response.Stream == ExecuteResponse.Types.StreamType.Stdout)
                    {
                        var data = response.Data;
                        if (data != null)
                        {
                            // The Go gRPC server streams complete lines ending in \n.
                            // Stripping trailing newlines is required to match standard .NET Process.OutputDataReceived behavior.
                            onOutput?.Invoke(data.TrimEnd('\r', '\n'));
                        }
                    }
                    else if (response.Stream == ExecuteResponse.Types.StreamType.Stderr)
                    {
                        var data = response.Data;
                        if (data != null)
                        {
                            onError?.Invoke(data.TrimEnd('\r', '\n'));
                        }
                    }
                    else if (response.Stream == ExecuteResponse.Types.StreamType.ExitCode)
                    {
                        return response.ExitCode;
                    }
                }
            }
            throw new InvalidOperationException("Workflow agent terminated stream connection without returning exit code.");
        }

        // Each host of a multi-host job has its own /__w, so whatever the runner writes to the workflow pod is
        // written to every host. `openContent` is called once per host, because a stream can only be sent once.
        private Task WriteToAllHostsAsync(ContainerInfo container, string path, Func<Stream> openContent, bool extractTar = false)
        {
            return Task.WhenAll(GetHostIPs(container).Select(async hostIP =>
            {
                using (var content = openContent())
                {
                    await WriteFileAsync(hostIP, path, content, extractTar);
                }
            }));
        }

        public async Task SyncWebhookPayloadAsync(IExecutionContext context, string localFilePath, string content)
        {
            if (!FeatureManager.IsNoSharedVolumeEnabled()) return;

            var podIP = context.Global.Container?.ContainerIP;
            if (!string.IsNullOrEmpty(podIP))
            {
                try
                {
                    var fileName = string.IsNullOrEmpty(localFilePath) ? "event.json" : Path.GetFileName(localFilePath);
                    var containerPath = $"/github/workflow/{fileName}";
                    context.Debug($"Syncing event payload to workflow pod: {containerPath}");
                    var payload = Encoding.UTF8.GetBytes(content ?? string.Empty);
                    await WriteToAllHostsAsync(context.Global.Container, containerPath, () => new MemoryStream(payload));
                }
                catch (Exception ex)
                {
                    context.Warning($"Failed to upload event payload to workflow pod: {ex.Message}");
                }
            }
        }

        public void InitializeFileCommand(IExecutionContext context, ContainerInfo container, string hostPath, string contextName)
        {
            if (!FeatureManager.IsNoSharedVolumeEnabled()) return;

            var targetContainer = container ?? context.Global.Container;
            var podIP = targetContainer?.ContainerIP;
            if (string.IsNullOrEmpty(podIP)) return;

            var containerPath = targetContainer?.TranslateToContainerPath(hostPath) ?? hostPath;
            context.Debug($"Initializing file command '{contextName}' at '{containerPath}' on pod IP '{podIP}'");

            Task.Run(async () =>
            {
                try
                {
                    await WriteToAllHostsAsync(targetContainer, containerPath, () => new MemoryStream());
                }
                catch (Exception ex)
                {
                    context.Warning($"Failed to initialize file command '{contextName}' on workflow pod: {ex.Message}");
                }
            }).GetAwaiter().GetResult();
        }

        public async Task SyncFileCommandsFromWorkflowPodAsync(IExecutionContext context, ContainerInfo container, string fileCommandDirectory, string fileSuffix, IEnumerable<IFileCommandExtension> commandExtensions)
        {
            if (!FeatureManager.IsNoSharedVolumeEnabled() || commandExtensions == null) return;

            var targetContainer = container ?? context.Global.Container;
            var podIP = targetContainer?.ContainerIP;
            if (string.IsNullOrEmpty(podIP)) return;

            var tasks = commandExtensions.Select(fileCommand =>
            {
                var hostPath = Path.Combine(fileCommandDirectory, fileCommand.FilePrefix + fileSuffix);
                var remotePath = targetContainer?.TranslateToContainerPath(hostPath) ?? hostPath;

                return Task.Run(async () =>
                {
                    try
                    {
                        context.Debug($"Syncing file command '{fileCommand.ContextName}' from remote '{remotePath}' -> local '{hostPath}'");
                        using (var localFileStream = new FileStream(hostPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            await ReadFileAsync(podIP, remotePath, localFileStream);
                        }
                    }
                    catch (Exception ex)
                    {
                        context.Debug($"No remote file command output retrieved for '{fileCommand.ContextName}': {ex.Message}");
                        if (!File.Exists(hostPath))
                        {
                            File.WriteAllBytes(hostPath, Array.Empty<byte>());
                        }
                    }
                });
            });

            await Task.WhenAll(tasks);
        }

        public async Task SyncFileToWorkflowPodAsync(IExecutionContext context, string hostPath)
        {
            if (!FeatureManager.IsNoSharedVolumeEnabled()) return;

            var targetContainer = context.Global.Container;
            var podIP = targetContainer?.ContainerIP;
            if (string.IsNullOrEmpty(podIP) || string.IsNullOrEmpty(hostPath) || !File.Exists(hostPath)) return;

            var remotePath = targetContainer?.TranslateToContainerPath(hostPath) ?? hostPath;
            context.Debug($"Syncing file to workflow pod: {hostPath} -> {remotePath}");
            await WriteToAllHostsAsync(targetContainer, remotePath, () => File.OpenRead(hostPath));
        }

        // ActionManager extracts downloaded GitHub action repositories under:
        //   _actions/<owner>/<repo>/<ref>  (3 path segments beneath _actions)
        // When a workflow references a sub-path action (e.g., "uses: owner/repo/subpath@ref"),
        // ActionManager.LoadAction appends the sub-path to definition.Directory:
        //   _actions/<owner>/<repo>/<ref>/<subpath...>
        // Because a sub-path action's manifest can reference files in parent or sibling
        // directories of the repository (e.g., "main: ../dist/index.cjs"), we resolve any
        // path deeper than <owner>/<repo>/<ref> back to the 3-segment repository root so the
        // entire action repository is synced to the workflow pod.
        private const int ActionRepoRootSegmentCount = 3;

        internal static string GetDirectoryToSync(string actionsDir, string hostDirectory)
        {
            var normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostDirectory));
            if (string.IsNullOrEmpty(actionsDir))
            {
                return normalizedDirectory;
            }

            var normalizedActionsDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(actionsDir));
            var prefix = normalizedActionsDir + Path.DirectorySeparatorChar;
            if (!normalizedDirectory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return normalizedDirectory;
            }

            var relativePath = normalizedDirectory.Substring(prefix.Length);
            var segments = relativePath.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= ActionRepoRootSegmentCount)
            {
                // segments[0] = <owner>, segments[1] = <repo>, segments[2] = <ref>
                return Path.Combine(normalizedActionsDir, segments[0], segments[1], segments[2]);
            }

            return normalizedDirectory;
        }

        public async Task SyncDirectoryToWorkflowPodAsync(IExecutionContext context, string hostDirectory)
        {
            if (!FeatureManager.IsNoSharedVolumeEnabled()) return;

            var podIP = context.Global.Container?.ContainerIP;
            if (string.IsNullOrEmpty(podIP) || string.IsNullOrEmpty(hostDirectory) || !Directory.Exists(hostDirectory)) return;

            var actionsDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(HostContext.GetDirectory(WellKnownDirectory.Actions)));
            var directoryToSync = GetDirectoryToSync(actionsDir, hostDirectory);
            if (!Directory.Exists(directoryToSync)) return;

            // Third-party downloaded actions under '_actions/' are immutable for a given job execution.
            // We cache and sync them only once per workflow pod to avoid redundant network transfers across steps.
            if (directoryToSync.StartsWith(actionsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                if (!_syncedDirectories.TryAdd(directoryToSync, 0))
                {
                    context.Debug($"Directory '{directoryToSync}' has already been synced to workflow pod.");
                    return;
                }
            }

            context.Debug($"Syncing directory tarball to workflow pod: {directoryToSync}");
            var tempDirectory = HostContext.GetDirectory(WellKnownDirectory.Temp);
            var tempTarPath = Path.Combine(tempDirectory, $"{Guid.NewGuid():N}.tar");

            try
            {
                await System.Formats.Tar.TarFile.CreateFromDirectoryAsync(directoryToSync, tempTarPath, false);

                var resolvedDirectory = context.Global.Container?.TranslateToContainerPath(directoryToSync) ?? directoryToSync;
                await WriteToAllHostsAsync(context.Global.Container, resolvedDirectory, () => File.OpenRead(tempTarPath), extractTar: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempTarPath))
                    {
                        File.Delete(tempTarPath);
                    }
                }
                catch (Exception ex)
                {
                    context.Debug($"Failed to delete local temporary tarball '{tempTarPath}': {ex.Message}");
                }
            }

            context.Debug($"Finished syncing directory '{directoryToSync}'.");
        }

        internal static string GetHostExtractionDirectory(string hostDirectory) =>
            Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostDirectory)));

        public async Task SyncDirectoryFromWorkflowPodAsync(IExecutionContext context, string hostDirectory)
        {
            if (!FeatureManager.IsNoSharedVolumeEnabled()) return;

            var container = context.Global.Container;
            var podIP = container?.ContainerIP;
            if (string.IsNullOrEmpty(podIP) || string.IsNullOrEmpty(hostDirectory)) return;

            var normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostDirectory));
            var resolvedDirectory = container.TranslateToContainerPath(hostDirectory);
            if (string.IsNullOrEmpty(resolvedDirectory)) return;

            var containerPath = resolvedDirectory.Replace('\\', '/').TrimEnd('/');
            var lastSlash = containerPath.LastIndexOf('/');
            if (lastSlash < 0)
            {
                throw new InvalidOperationException($"Invalid container path resolved: {containerPath}");
            }
            var parentDir = containerPath.Substring(0, lastSlash);
            var dirName = containerPath.Substring(lastSlash + 1);

            var tempTarName = $"{Guid.NewGuid():N}.tar";
            var remoteTarPath = $"/tmp/{tempTarName}";

            context.Debug($"Archiving directory inside container: {containerPath} -> {remoteTarPath}");

            // On a multi-host job this reads from the first host only, like the other reads from the workflow pod.
            var tarArgs = $"-cf {remoteTarPath} -C '{parentDir}' '{dirName}'";
            var exitCode = await ExecuteOnHostAsync(
                podIP,
                BuildExecuteRequest(workingDirectory: "/", fileName: "tar", arguments: tarArgs),
                onOutput: line => context.Debug($"tar stdout: {line}"),
                onError: line => context.Warning($"tar stderr: {line}"),
                cancellationToken: context.CancellationToken);

            if (exitCode != 0)
            {
                throw new InvalidOperationException($"Failed to archive local action directory inside container. tar exit code: {exitCode}");
            }

            var tempDirectory = HostContext.GetDirectory(WellKnownDirectory.Temp);
            var localTarPath = Path.Combine(tempDirectory, $"{Guid.NewGuid():N}.tar");

            try
            {
                context.Debug($"Syncing directory tarball from workflow pod: {remoteTarPath} -> {localTarPath}");
                using (var localFileStream = new FileStream(localTarPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await ReadFileAsync(podIP, remoteTarPath, localFileStream);
                }

                var hostParentDir = GetHostExtractionDirectory(normalizedDirectory);
                if (!Directory.Exists(hostParentDir))
                {
                    Directory.CreateDirectory(hostParentDir);
                }

                context.Debug($"Extracting tarball on host to: {hostParentDir}");
                System.Formats.Tar.TarFile.ExtractToDirectory(localTarPath, hostParentDir, overwriteFiles: true);
            }
            finally
            {
                // Clean up local temp tarball
                try
                {
                    if (File.Exists(localTarPath))
                    {
                        File.Delete(localTarPath);
                    }
                }
                catch (Exception ex)
                {
                    context.Debug($"Failed to delete local temporary tarball '{localTarPath}': {ex.Message}");
                }

                // Clean up remote temp tarball in container
                try
                {
                    context.Debug($"Cleaning up remote tarball inside container: {remoteTarPath}");
                    await ExecuteOnHostAsync(
                        podIP,
                        BuildExecuteRequest(workingDirectory: "/", fileName: "rm", arguments: $"-f {remoteTarPath}"),
                        onOutput: null,
                        onError: null,
                        cancellationToken: context.CancellationToken);
                }
                catch (Exception ex)
                {
                    context.Debug($"Failed to delete remote temporary tarball '{remoteTarPath}': {ex.Message}");
                }
            }
            context.Debug($"Finished syncing directory '{hostDirectory}' from workflow pod.");
        }
    }
}
