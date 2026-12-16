using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Esiur.Core
{
    public class InvocationContext
    {
        readonly uint CallbackId;
        readonly object _stateLock = new object();
        readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        readonly SemaphoreSlim _moveLock = new SemaphoreSlim(1, 1);
        TaskCompletionSource<bool> _resumeSignal = CompletedSignal();

        IAsyncEnumeratorAdapter _asyncEnumerator;
        IEnumerator _enumerator;
        bool _halted;
        List<Action> _whenEnded;

        internal StreamMode StreamMode { get; private set; }
        internal bool Pausable { get; private set; }
        internal IResource Resource { get; private set; }
        internal FunctionDef Function { get; private set; }

        /// <summary>The call the execution serves, which is answered once.</summary>
        internal EpConnection.ServedCall Call { get; set; }

        /// <summary>
        /// At a relay, the stream at the next node that this execution passes on; it has no source
        /// of its own then.
        /// </summary>
        internal AsyncStreamReply Upstream { get; set; }

        internal volatile bool Ended;

        /// <summary>
        /// Whether the <c>Stream</c> reply was sent: from then on <c>TerminateExecution</c> ends
        /// the stream, and before it cancels the call (docs/call-deadline.md, "Cancel").
        /// </summary>
        internal volatile bool StreamStarted;

        ServedDeadline _deadline;

        /// <summary>
        /// Gets a token that is cancelled when the caller terminates this execution or cancels the
        /// call, and when the deadline of the call passes (docs/call-deadline.md): the call is then
        /// answered, <c>Cancelled</c> or <c>DeadlineExceeded</c>, and the result of a function that
        /// runs on is dropped.
        /// </summary>
        public CancellationToken CancellationToken => _cancellation.Token;

        /// <summary>
        /// Gets the time left of the deadline of the call, zero once it has passed, or
        /// <see langword="null"/> for a call without one. A function that calls another resource
        /// passes it on as <see cref="EpCallOptions.Deadline"/>.
        /// </summary>
        public TimeSpan? TimeLeft => _deadline?.TimeLeft;

        /// <summary>Whether a cancel of the caller, not the deadline, ended the call.</summary>
        internal bool Cancelled => _deadline?.Cancelled == true;

        /// <summary>
        /// Gets whether a pausable execution is currently halted.
        /// </summary>
        public bool IsHalted
        {
            get
            {
                lock (_stateLock)
                    return _halted;
            }
        }

        public void Chunk(object value)
        {
            if (Ended)
                throw new Exception("Execution has ended.");


            // An item of a stream that the peer's limits refuse ends the stream: it was answered
            // with ParserLimitExceeded, and the code producing items is stopped here
            // (docs/tensor-arguments.md, "Events and stream items").
            if (!SendItem(value, out var refused))
                throw new Exception("Execution has ended.");

            if (refused && StreamMode != StreamMode.None)
                throw new StreamItemRefusedException();
        }

        /// <summary>
        /// Sends an item, unless the deadline of the call has answered it: then false. One that the
        /// peer's limits refuse answers the call, and nothing else does any more.
        /// </summary>
        internal bool SendItem(object value, out bool refused)
        {
            var sent = true;
            var open = SendPart(() => sent = Connection.SendCallChunk(CallbackId, value, Call));

            refused = !sent;
            return open;
        }

        bool SendPart(Action send)
        {
            if (_deadline != null)
                return _deadline.SendPart(send);

            send();
            return true;
        }

        public void Progress(uint value, uint max)
        {
            if (Ended)
                throw new Exception("Execution has ended.");

            // Nothing once the caller has its ending reply: a chunk the peer's limits refused.
            if (!SendPart(() =>
                {
                    if (Call?.IsAnswered != true)
                        Connection.SendProgress(CallbackId, value, max);
                }))
                throw new Exception("Execution has ended.");
        }

        public void Warning(byte level, string message)
        {
            if (Ended)
                throw new Exception("Execution has ended.");

            if (!SendPart(() =>
                {
                    if (Call?.IsAnswered != true)
                        Connection.SendWarning(CallbackId, level, message);
                }))
                throw new Exception("Execution has ended.");
        }

        public EpConnection Connection { get; internal set; }

        internal InvocationContext(EpConnection connection, uint callbackId)
        {
            Connection = connection;
            CallbackId = callbackId;
        }

        internal void BindOperation(IResource resource, FunctionDef function)
        {
            Resource = resource;
            Function = function;
        }

        /// <summary>The call runs under this deadline, which tells its function when it passes.</summary>
        internal void BindDeadline(ServedDeadline deadline)
        {
            _deadline = deadline;
            deadline?.WhenPassed(DeadlinePassed);
        }

        void DeadlinePassed()
        {
            lock (_stateLock)
            {
                // A stream is terminated by the connection, as TerminateExecution terminates it.
                if (StreamMode != StreamMode.None)
                    return;

                Ended = true;
            }

            _cancellation.Cancel();
        }

        /// <summary>
        /// Whether the end of the execution may answer its call; false once its deadline has, or an
        /// item the peer's limits refused. True once.
        /// </summary>
        internal bool TryEndCall() => (_deadline?.TryEnd() ?? true) && Call?.TryAnswer() != false;

        internal void InitializeStream(StreamMode streamMode, bool pausable)
        {
            lock (_stateLock)
                StreamMode = streamMode;
            Pausable = pausable;
        }

        /// <summary>
        /// Runs <paramref name="action"/> once the execution ends or is terminated; at once when it
        /// has. The argument leases of a streamed call end with the stream.
        /// </summary>
        internal void WhenEnded(Action action)
        {
            lock (_stateLock)
            {
                if (!Ended)
                {
                    (_whenEnded ??= new List<Action>()).Add(action);
                    return;
                }
            }

            action();
        }

        void RunWhenEnded()
        {
            Action[] actions;

            lock (_stateLock)
            {
                actions = _whenEnded?.ToArray() ?? Array.Empty<Action>();
                _whenEnded = null;
            }

            foreach (var action in actions)
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Esiur.Misc.Global.Log(ex);
                }
            }
        }

        internal bool SetAsyncEnumerable(object enumerable)
        {
            var asyncEnumerableInterface = enumerable.GetType()
                .GetInterfaces()
                .Concat(new[] { enumerable.GetType() })
                .FirstOrDefault(x => x.IsGenericType &&
                                     x.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>));

            if (asyncEnumerableInterface == null)
                return false;

            var itemType = asyncEnumerableInterface.GetGenericArguments()[0];
            var adapterType = typeof(AsyncEnumeratorAdapter<>).MakeGenericType(itemType);
            _asyncEnumerator = (IAsyncEnumeratorAdapter)Activator.CreateInstance(
                adapterType, enumerable, _cancellation.Token);
            return true;
        }

        internal void SetEnumerable(IEnumerable enumerable)
        {
            _enumerator = enumerable.GetEnumerator();
        }

        internal async Task<(bool HasValue, object Value)> PullAsync()
        {
            if (StreamMode != StreamMode.Pull || _asyncEnumerator == null)
                throw new InvalidOperationException("Execution is not an asynchronous pull stream.");

            await _moveLock.WaitAsync(_cancellation.Token);
            try
            {
                await WaitWhileHaltedAsync();
                _cancellation.Token.ThrowIfCancellationRequested();

                var hasValue = await _asyncEnumerator.MoveNextAsync();
                return (hasValue, hasValue ? _asyncEnumerator.Current : null);
            }
            finally
            {
                _moveLock.Release();
            }
        }

        internal async Task<(bool HasValue, object Value)> MoveNextAsync()
        {
            if (_enumerator == null)
                throw new InvalidOperationException("Execution is not a synchronous stream.");

            await _moveLock.WaitAsync(_cancellation.Token);
            try
            {
                await WaitWhileHaltedAsync();
                _cancellation.Token.ThrowIfCancellationRequested();

                var hasValue = _enumerator.MoveNext();
                return (hasValue, hasValue ? _enumerator.Current : null);
            }
            finally
            {
                _moveLock.Release();
            }
        }

        internal bool Halt()
        {
            lock (_stateLock)
            {
                if (Ended || !Pausable || _halted)
                    return false;

                _halted = true;
                _resumeSignal = NewSignal();
                return true;
            }
        }

        internal bool Resume()
        {
            TaskCompletionSource<bool> resumeSignal;

            lock (_stateLock)
            {
                if (Ended || !Pausable || !_halted)
                    return false;

                _halted = false;
                resumeSignal = _resumeSignal;
            }

            resumeSignal.TrySetResult(true);
            return true;
        }

        /// <summary>
        /// Asynchronously waits until a halted execution is resumed.
        /// </summary>
        public async Task WaitWhileHaltedAsync()
        {
            Task resumeTask;

            lock (_stateLock)
                resumeTask = _resumeSignal.Task;

            await resumeTask;
            _cancellation.Token.ThrowIfCancellationRequested();
        }

        /// <param name="afterMove">
        /// Whether a source that is making an item is disposed only once it has made it, or has
        /// stopped, and not while it runs. Everything else is done at once.
        /// </param>
        internal async Task TerminateAsync(bool afterMove = false)
        {
            TaskCompletionSource<bool> resumeSignal;

            lock (_stateLock)
            {
                if (Ended)
                    return;

                Ended = true;
                _halted = false;
                resumeSignal = _resumeSignal;
            }

            resumeSignal.TrySetResult(true);
            RunWhenEnded();

            try
            {
                _cancellation.Cancel();
            }
            catch (Exception ex)
            {
                // What code runs when it is told does not keep the source.
                Esiur.Misc.Global.Log(ex);
            }

            TerminateUpstream();

            if (afterMove)
                await _moveLock.WaitAsync();

            try
            {
                if (_asyncEnumerator != null)
                    await _asyncEnumerator.DisposeAsync();

                (_enumerator as IDisposable)?.Dispose();
            }
            finally
            {
                if (afterMove)
                    _moveLock.Release();
            }
        }

        /// <summary>Tells the next node, whose answer is not waited for; nothing once its stream has ended.</summary>
        internal void TerminateUpstream()
        {
            try
            {
                Upstream?.Terminate();
            }
            catch (Exception ex)
            {
                // Its connection cannot send: the node ends the stream with the connection.
                Esiur.Misc.Global.Log(ex);
            }
        }

        internal async Task EndAsync()
        {
            TaskCompletionSource<bool> resumeSignal;

            lock (_stateLock)
            {
                if (Ended)
                    return;

                Ended = true;
                _halted = false;
                resumeSignal = _resumeSignal;
            }

            resumeSignal.TrySetResult(true);
            RunWhenEnded();

            if (_asyncEnumerator != null)
                await _asyncEnumerator.DisposeAsync();

            (_enumerator as IDisposable)?.Dispose();
        }

        static TaskCompletionSource<bool> NewSignal()
            => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        static TaskCompletionSource<bool> CompletedSignal()
        {
            var signal = NewSignal();
            signal.SetResult(true);
            return signal;
        }
    }

    /// <summary>An item of a stream the peer's limits refused; the stream ends with it, already answered.</summary>
    sealed class StreamItemRefusedException : Exception
    {
        internal StreamItemRefusedException()
            : base("The item was refused by the peer's limits; the stream ended.")
        {
        }
    }

    interface IAsyncEnumeratorAdapter
    {
        object Current { get; }
        ValueTask<bool> MoveNextAsync();
        ValueTask DisposeAsync();
    }

    sealed class AsyncEnumeratorAdapter<T> : IAsyncEnumeratorAdapter
    {
        readonly IAsyncEnumerator<T> _enumerator;

        public object Current => _enumerator.Current;

        public AsyncEnumeratorAdapter(IAsyncEnumerable<T> enumerable, CancellationToken cancellationToken)
        {
            _enumerator = enumerable.GetAsyncEnumerator(cancellationToken);
        }

        public ValueTask<bool> MoveNextAsync() => _enumerator.MoveNextAsync();
        public ValueTask DisposeAsync() => _enumerator.DisposeAsync();
    }
}
