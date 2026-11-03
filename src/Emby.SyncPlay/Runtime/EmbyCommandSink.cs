using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.SyncPlay.Core;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;

namespace Emby.SyncPlay.Runtime
{
    internal sealed class EmbyCommandSink : ISyncPlayCommandSink
    {
        private readonly ISessionManager _sessionManager;
        private readonly ILogger _logger;

        public EmbyCommandSink(ISessionManager sessionManager, ILogger logger)
        {
            _sessionManager = sessionManager;
            _logger = logger;
        }

        public async Task SendAsync(string sessionId, string messageName, object data, CancellationToken cancellationToken)
        {
            // HTTP snapshots are the fallback. Native playstate commands cannot
            // carry membership/epoch scope and must not outlive a departed room.
            try
            {
                var session = _sessionManager.Sessions.FirstOrDefault(item =>
                    item != null && string.Equals(item.Id, sessionId, StringComparison.OrdinalIgnoreCase));
                var controllers = session?.SessionControllers?
                    .Where(controller => controller != null && controller.IsSessionActive && controller.SupportsMediaControl)
                    .ToArray();
                if (controllers == null || controllers.Length == 0) { return; }

                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    var messageId = (data as SyncPlayCommand)?.EventId ?? Guid.NewGuid().ToString("N");
                    var send = Task.WhenAll(controllers.Select(controller =>
                        controller.SendMessage(messageName, messageId, data, timeout.Token)));
                    if (await Task.WhenAny(send, Task.Delay(2000, cancellationToken)).ConfigureAwait(false) == send)
                    {
                        await send.ConfigureAwait(false);
                    }
                    else
                    {
                        timeout.Cancel();
                        // Observe late failures even if a controller ignores cancellation.
                        _ = send.ContinueWith(task => { var ignored = task.Exception; },
                            TaskContinuationOptions.OnlyOnFaulted);
                    }
                }
            }
            catch (Exception exception)
            {
                _logger.ErrorException("[SyncPlay] Push delivery failed; HTTP state remains available.", exception);
            }
        }
    }
}
