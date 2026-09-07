// <copyright file="McpHttpServer.cs" company="yokkenUA">
// Copyright (c) yokkenUA. All rights reserved.
// </copyright>

namespace McpBridge.Mcp
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Net;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    ///     Minimal MCP endpoint (JSON-RPC 2.0 over streamable HTTP, loopback only, stateless).
    ///     Hand-rolled on <see cref="HttpListener"/> on purpose: pulling ASP.NET Core into a plugin
    ///     assembly-load-context would make hot-unload unreliable.
    /// </summary>
    internal sealed class McpHttpServer : IDisposable
    {
        private const string DefaultProtocolVersion = "2025-06-18";
        private const string ServerName = "gamehelper-bridge";
        private const string ServerVersion = "0.1.0";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = false,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,

            // Game floats are genuinely infinite sometimes -- a permanent buff's remaining duration, a
            // resistance cap, an unset threshold. Plain JSON has no literal for those, so the serializer
            // THROWS mid-response and the whole tool call fails with nothing readable (hit live on an
            // Expedition relic object whose buff never expires). Emit them as the named literals instead:
            // the reader sees "Infinity" / "NaN" rather than losing the entity.
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,

            // Same class of failure, found on the patch day after: a field value read out of the
            // game is boxed into `object`, and System.Text.Json REFUSES IntPtr outright (it is a
            // platform-dependent pointer type) by throwing NotSupportedException. That killed the
            // per-struct field table of `offsets_verify` for EVERY struct, not just a degraded one --
            // and that table is what hands over the recovered `configured -> candidate` offsets, i.e.
            // precisely what a patch day needs. The summary kept working because its detail is a
            // string, so the tool looked healthy right up to the point of being useful.
            Converters = { new IntPtrJsonConverter() },
        };

        private readonly ToolCatalog catalog;
        private readonly Action<string> log;
        private HttpListener listener;
        private CancellationTokenSource cts;
        private Thread acceptThread;

        public McpHttpServer(ToolCatalog catalog, Action<string> log)
        {
            this.catalog = catalog;
            this.log = log ?? (_ => { });
        }

        /// <summary>Gets a value indicating whether the endpoint is accepting requests.</summary>
        public bool Running => this.listener != null && this.listener.IsListening;

        /// <summary>Gets the last error message, if the endpoint failed to start.</summary>
        public string LastError { get; private set; }

        /// <summary>Gets the port currently bound.</summary>
        public int Port { get; private set; }

        /// <summary>Gets the number of tool calls served since start.</summary>
        public long RequestsServed { get; private set; }

        /// <summary>Starts the endpoint on 127.0.0.1.</summary>
        public bool Start(int port)
        {
            this.Stop();
            this.LastError = null;

            try
            {
                this.listener = new HttpListener();
                this.listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                this.listener.Start();
                this.Port = port;
                this.cts = new CancellationTokenSource();
                this.acceptThread = new Thread(this.AcceptLoop)
                {
                    IsBackground = true,
                    Name = "McpBridge-http",
                };
                this.acceptThread.Start();
                this.log($"MCP endpoint listening on http://127.0.0.1:{port}/");
                return true;
            }
            catch (Exception ex)
            {
                this.LastError = ex.Message;
                this.log($"failed to start on port {port}: {ex.Message}");
                this.listener = null;
                return false;
            }
        }

        /// <summary>Stops the endpoint.</summary>
        public void Stop()
        {
            try
            {
                this.cts?.Cancel();
                if (this.listener != null)
                {
                    if (this.listener.IsListening)
                    {
                        this.listener.Stop();
                    }

                    this.listener.Close();
                }
            }
            catch (Exception ex)
            {
                this.log($"stop failed: {ex.Message}");
            }
            finally
            {
                this.listener = null;
                this.cts?.Dispose();
                this.cts = null;
                this.acceptThread = null;
            }
        }

        /// <inheritdoc/>
        public void Dispose() => this.Stop();

        private void AcceptLoop()
        {
            var local = this.listener;
            while (local != null && local.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = local.GetContext();
                }
                catch (HttpListenerException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (InvalidOperationException)
                {
                    return;
                }

                Task.Run(() =>
                {
                    try
                    {
                        this.Handle(context);
                    }
                    catch (Exception ex)
                    {
                        this.log($"request failed: {ex.Message}");
                    }
                });
            }
        }

        private void Handle(HttpListenerContext context)
        {
            var request = context.Request;
            var response = context.Response;
            response.AddHeader("Cache-Control", "no-store");

            if (request.HttpMethod == "DELETE")
            {
                Write(response, 200, "{}");
                return;
            }

            if (request.HttpMethod == "GET")
            {
                // No server-initiated stream in this build; clients fall back to plain POST.
                Write(response, 405, "{\"error\":\"SSE stream not supported; POST JSON-RPC instead\"}");
                return;
            }

            if (request.HttpMethod != "POST")
            {
                Write(response, 405, "{\"error\":\"method not allowed\"}");
                return;
            }

            string body;
            using (var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8))
            {
                body = reader.ReadToEnd();
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                Write(response, 400, "{\"error\":\"empty body\"}");
                return;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(body);
            }
            catch (JsonException ex)
            {
                Write(response, 400, Serialize(ErrorEnvelope(null, -32700, "parse error: " + ex.Message)));
                return;
            }

            using (document)
            {
                if (document.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var replies = new List<object>();
                    foreach (var item in document.RootElement.EnumerateArray())
                    {
                        var reply = this.Dispatch(item);
                        if (reply != null)
                        {
                            replies.Add(reply);
                        }
                    }

                    if (replies.Count == 0)
                    {
                        Write(response, 202, string.Empty);
                        return;
                    }

                    Write(response, 200, Serialize(replies));
                    return;
                }

                var single = this.Dispatch(document.RootElement);
                if (single == null)
                {
                    Write(response, 202, string.Empty);
                    return;
                }

                Write(response, 200, Serialize(single));
            }
        }

        private object Dispatch(JsonElement message)
        {
            var method = message.TryGetProperty("method", out var m) ? m.GetString() : null;
            var hasId = message.TryGetProperty("id", out var idElement) && idElement.ValueKind != JsonValueKind.Null;
            object id = null;
            if (hasId)
            {
                id = idElement.ValueKind == JsonValueKind.Number ? idElement.GetInt64() : (object)idElement.GetString();
            }

            if (string.IsNullOrEmpty(method))
            {
                return hasId ? ErrorEnvelope(id, -32600, "invalid request: no method") : null;
            }

            // Notifications carry no id and expect no response.
            if (!hasId)
            {
                return null;
            }

            try
            {
                switch (method)
                {
                    case "initialize":
                        return ResultEnvelope(id, this.Initialize(message));

                    case "ping":
                        return ResultEnvelope(id, new { });

                    case "tools/list":
                        return ResultEnvelope(id, new { tools = this.catalog.Descriptors });

                    case "resources/list":
                        return ResultEnvelope(id, new { resources = Array.Empty<object>() });

                    case "prompts/list":
                        return ResultEnvelope(id, new { prompts = Array.Empty<object>() });

                    case "tools/call":
                        return ResultEnvelope(id, this.CallTool(message));

                    default:
                        return ErrorEnvelope(id, -32601, $"method not found: {method}");
                }
            }
            catch (Exception ex)
            {
                return ErrorEnvelope(id, -32603, ex.Message);
            }
        }

        private object Initialize(JsonElement message)
        {
            var protocolVersion = DefaultProtocolVersion;
            if (message.TryGetProperty("params", out var p) &&
                p.TryGetProperty("protocolVersion", out var v) &&
                v.ValueKind == JsonValueKind.String)
            {
                protocolVersion = v.GetString();
            }

            return new
            {
                protocolVersion,
                capabilities = new { tools = new { listChanged = false } },
                serverInfo = new { name = ServerName, version = ServerVersion },
                instructions = "Read-only bridge into a running GameHelper. Offsets come from GameHelper " +
                               "itself, so this stays valid across game patches as long as GameHelper does.",
            };
        }

        private object CallTool(JsonElement message)
        {
            if (!message.TryGetProperty("params", out var parameters))
            {
                throw new InvalidOperationException("tools/call requires params");
            }

            var name = parameters.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.IsNullOrEmpty(name))
            {
                throw new InvalidOperationException("tools/call requires params.name");
            }

            JsonElement arguments = default;
            var hasArguments = parameters.TryGetProperty("arguments", out arguments) &&
                               arguments.ValueKind == JsonValueKind.Object;

            using var empty = JsonDocument.Parse("{}");
            var effective = hasArguments ? arguments : empty.RootElement;

            this.RequestsServed++;

            try
            {
                var payload = this.catalog.Call(name, effective);
                return new
                {
                    content = new object[] { new { type = "text", text = Serialize(payload) } },
                    isError = false,
                };
            }
            catch (Exception ex)
            {
                return new
                {
                    content = new object[] { new { type = "text", text = ex.Message } },
                    isError = true,
                };
            }
        }

        private static object ResultEnvelope(object id, object result) => new
        {
            jsonrpc = "2.0",
            id,
            result,
        };

        private static object ErrorEnvelope(object id, int code, string messageText) => new
        {
            jsonrpc = "2.0",
            id,
            error = new { code, message = messageText },
        };

        /// <summary>
        ///     Renders a pointer as a "0x..." string, matching how the rest of the bridge already
        ///     reports addresses (ToolCatalog.Hex), so a pointer that reaches the wire through an
        ///     <see cref="object"/>-typed field reads the same as one the tool formatted itself.
        /// </summary>
        private sealed class IntPtrJsonConverter : JsonConverter<IntPtr>
        {
            public override IntPtr Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
                => throw new NotSupportedException("the bridge is read-only; pointers are never read back");

            public override void Write(Utf8JsonWriter writer, IntPtr value, JsonSerializerOptions options)
                => writer.WriteStringValue("0x" + ((ulong)value).ToString("X", CultureInfo.InvariantCulture));
        }

        private static string Serialize(object payload) => JsonSerializer.Serialize(payload, JsonOptions);

        private static void Write(HttpListenerResponse response, int status, string body)
        {
            try
            {
                response.StatusCode = status;
                response.ContentType = "application/json";
                var bytes = Encoding.UTF8.GetBytes(body ?? string.Empty);
                response.ContentLength64 = bytes.Length;
                response.OutputStream.Write(bytes, 0, bytes.Length);
            }
            catch (Exception)
            {
                // Client hung up; nothing to do.
            }
            finally
            {
                try
                {
                    response.OutputStream.Close();
                }
                catch (Exception)
                {
                    // Ignore.
                }
            }
        }
    }
}
