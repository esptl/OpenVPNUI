using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Esp.Tools.OpenVPN.IPCProtocol;
using Esp.Tools.OpenVPN.IPCProtocol.Controller.Messages;

namespace Esp.Tools.OpenVPN.Hosting.PipeServers
{
    public abstract class BasePipeServer
    {
        private const int BufferSize = 200000;
        private readonly byte[] _buffer = new byte[BufferSize];
        private readonly int _maxConnections;
        private readonly string _pipeName;
        private IEnumerable<IMessageReader> _messageReaders;
        private readonly CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private Task _task;
        private volatile NamedPipeServerStream _pipeServer;

        protected BasePipeServer(string pPipeName, int pMaxConnections)
        {
            _pipeName = pPipeName;
            _maxConnections = pMaxConnections;
        }

        // Do not publish a pipe until the concrete handler and its dependencies are ready.
        protected void StartListening()
        {
            if (_task != null) throw new InvalidOperationException("Already listening");
            _messageReaders = MessageReaders;
            // Store the actual lifetime task before Shutdown can observe it.
            _task = Task.Run(RunConnectLoop);
        }

        protected abstract IEnumerable<PipeAccessRule> PipeAccessRules { get; }
        protected abstract IEnumerable<IMessageReader> MessageReaders { get; }
        protected abstract Task OnConnection();

        private NamedPipeServerStream CreatePipe()
        {
            var security = new PipeSecurity();
            foreach (var rule in PipeAccessRules) security.AddAccessRule(rule);
            return new NamedPipeServerStream(_pipeName, PipeDirection.InOut, _maxConnections,
                PipeTransmissionMode.Message, PipeOptions.Asynchronous, BufferSize, BufferSize, security);
        }

        private async Task RunConnectLoop()
        {
            var token = _cancellationTokenSource.Token;
            while (!token.IsCancellationRequested)
            {
                // Never reuse a broken/disconnected Windows pipe instance for the next client.
                using (var pipe = CreatePipe())
                {
                    _pipeServer = pipe;
                    try
                    {
                        await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                        await OnConnection().ConfigureAwait(false);
                        await SendMessageAsync(new InitializedMessage(0)).ConfigureAwait(false);
                        while (!token.IsCancellationRequested)
                        {
                            var count = await pipe.ReadAsync(_buffer, 0, _buffer.Length, token).ConfigureAwait(false);
                            if (count == 0) break;
                            var data = new byte[count];
                            Array.Copy(_buffer, data, count);
                            await UtilityMethods.ReadMessage(data, _messageReaders).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch (IOException) { /* Client closed, including before its first response. */ }
                    catch (InvalidOperationException) { /* Pipe disposed/disconnected during shutdown. */ }
                    finally { _pipeServer = null; }
                }
            }
        }

        protected async Task SendMessageAsync(IMessage pMessage)
        {
            var pipe = _pipeServer;
            if (pipe == null) return;
            var token = _cancellationTokenSource.Token;
            var locked = false;
            try
            {
                await _writeLock.WaitAsync(token).ConfigureAwait(false);
                locked = true;
                if (pipe.IsConnected && pipe.CanWrite)
                    await UtilityMethods.WriteCommandResultAsync(pipe, pMessage, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (IOException) { /* A peer disconnect is a normal end of this session. */ }
            catch (InvalidOperationException) { /* The captured pipe was closed or replaced. */ }
            finally { if (locked) _writeLock.Release(); }
        }

        public async Task Shutdown()
        {
            _cancellationTokenSource.Cancel();
            // Unblock both a pending accept and any read/write before awaiting the lifetime task.
            _pipeServer?.Dispose();
            await _task.ConfigureAwait(false);
        }
    }
}