using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Emby.SyncPlay.Core;
using Emby.SyncPlay.Runtime;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Services;

namespace Emby.SyncPlay.Api
{
    [Route("/SyncPlay/Rooms", "POST")]
    public sealed class CreateRoomRequest : IReturn<JoinRoomResult>
    {
        public string Name { get; set; }

        public long? PositionTicks { get; set; }

        public bool? IsPaused { get; set; }
    }

    [Route("/SyncPlay/Rooms/{Code}", "GET")]
    public sealed class GetRoomRequest : IReturn<RoomDto>
    {
        public string Code { get; set; }
    }

    [Route("/SyncPlay/Rooms/{Code}/Join", "POST")]
    public sealed class JoinRoomRequest : IReturn<JoinRoomResult>
    {
        public string Code { get; set; }
    }

    [Route("/SyncPlay/Rooms/Leave", "POST")]
    public sealed class LeaveRoomRequest : IReturn<bool>
    {
        public string MemberToken { get; set; }
    }

    [Route("/SyncPlay/Rooms/{Code}", "DELETE")]
    [Route("/SyncPlay/Rooms/{Code}/Close", "POST")]
    public sealed class CloseRoomRequest : IReturn<bool>
    {
        public string MemberToken { get; set; }
        public string Code { get; set; }
    }

    [Route("/SyncPlay/Status", "GET")]
    public sealed class GetSyncPlayStatusRequest : IReturn<JoinRoomResult>
    {
    }

    [Route("/SyncPlay/Events", "POST")]
    public sealed class PostSyncPlayEventRequest : IReturn<SyncPlayEventResult>
    {
        public string MessageType { get; set; }

        public SyncPlaySocketEnvelope Data { get; set; }
    }

    [Route("/SyncPlay/Client.js", "GET")]
    [Unauthenticated]
    public sealed class GetSyncPlayClientRequest : IReturn<Stream>
    {
    }

    [Route("/SyncPlay/Client.css", "GET")]
    [Unauthenticated]
    public sealed class GetSyncPlayCssRequest : IReturn<Stream>
    {
    }

    [Authenticated]
    public sealed class SyncPlayService : IService, IRequiresRequest
    {
        public IRequest Request { get; set; }

        public object Post(CreateRoomRequest request)
        {
            EnsureReady();
            var session = GetCurrentSession();
            var nowPlaying = session.NowPlayingItem;
            long itemId = 0;
            if (nowPlaying != null) { long.TryParse(nowPlaying.Id, out itemId); }

            var playState = session.PlayState;
            return SyncPlayRuntime.Rooms.CreateRoom(
                ToDescriptor(session),
                itemId,
                nowPlaying?.Name,
                request?.PositionTicks ?? playState?.PositionTicks ?? 0,
                request?.IsPaused ?? playState?.IsPaused ?? false,
                request?.Name);
        }

        public object Get(GetRoomRequest request)
        {
            EnsureReady();
            var session = GetCurrentSession();
            var room = SyncPlayRuntime.Rooms.GetRoom(request.Code, session.Id);
            if (room == null)
            {
                throw new ArgumentException("房间不存在或已经关闭。");
            }

            return room;
        }

        public async Task<object> Post(JoinRoomRequest request)
        {
            EnsureReady();
            var session = GetCurrentSession();
            return await SyncPlayRuntime.Rooms.JoinRoomAsync(
                    request.Code,
                    ToDescriptor(session),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }

        public object Post(LeaveRoomRequest request)
        {
            EnsureReady();
            if (string.IsNullOrWhiteSpace(request.MemberToken)) { throw new ArgumentException("Membership token is required."); }
            return SyncPlayRuntime.Rooms.LeaveRoom(GetCurrentSession().Id, request.MemberToken);
        }

        public object Post(CloseRoomRequest request) => Delete(request);

        public object Delete(CloseRoomRequest request)
        {
            EnsureReady();
            if (string.IsNullOrWhiteSpace(request.MemberToken)) { throw new ArgumentException("Membership token is required."); }
            return SyncPlayRuntime.Rooms.CloseRoom(request.Code, GetCurrentSession().Id, false, request.MemberToken);
        }

        public object Get(GetSyncPlayStatusRequest request)
        {
            EnsureReady();
            return SyncPlayRuntime.Rooms.GetStatus(GetCurrentSession().Id);
        }

        public async Task<object> Post(PostSyncPlayEventRequest request)
        {
            EnsureReady();
            if (request == null || string.IsNullOrWhiteSpace(request.MessageType) || request.Data == null ||
                string.IsNullOrWhiteSpace(request.Data.RoomCode) || request.Data.ClientSequence <= 0 ||
                string.IsNullOrWhiteSpace(request.Data.ClientInstanceId))
            {
                throw new ArgumentException("Invalid SyncPlay event.");
            }

            var session = GetCurrentSession();
            var serverReceiveUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var accepted = await SyncPlayRuntime.Rooms.ProcessSocketMessageAsync(
                    request.MessageType,
                    request.Data,
                    CancellationToken.None,
                    session.Id)
                .ConfigureAwait(false);
            var roomStatus = SyncPlayRuntime.Rooms.GetStatus(session.Id);
            return new SyncPlayEventResult
            {
                Accepted = accepted && roomStatus != null,
                ServerReceiveUnixMs = serverReceiveUnixMs,
                ServerSendUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Room = roomStatus?.Room
            };
        }

        private SessionInfo GetCurrentSession()
        {
            var authorization = SyncPlayRuntime.Authorization.GetAuthorizationInfo(Request);
            if (authorization == null)
            {
                throw new UnauthorizedAccessException("Emby authentication is required.");
            }

            var session = SyncPlayRuntime.Sessions.Sessions.FirstOrDefault(item =>
                item != null && item.InternalDeviceId == authorization.DeviceId);
            if (session == null)
            {
                throw new InvalidOperationException("找不到当前浏览器对应的 Emby 播放会话，请刷新播放器后重试。");
            }

            return session;
        }

        private static SessionDescriptor ToDescriptor(SessionInfo session)
        {
            return new SessionDescriptor
            {
                SessionId = session.Id,
                UserId = session.UserId,
                UserName = session.UserName,
                DeviceName = session.DeviceName
            };
        }

        private static void EnsureReady()
        {
            if (!SyncPlayRuntime.IsReady)
            {
                throw new InvalidOperationException("SyncPlay is still starting. Please retry in a moment.");
            }
        }
    }

    [Unauthenticated]
    public sealed class SyncPlayAssetService : IService, IRequiresRequest
    {
        public IRequest Request { get; set; }

        public Stream Get(GetSyncPlayClientRequest request)
        {
            Request.Response.ContentType = "application/javascript; charset=utf-8";
            return GetResource("Emby.SyncPlay.Web.client.js");
        }

        public Stream Get(GetSyncPlayCssRequest request)
        {
            Request.Response.ContentType = "text/css; charset=utf-8";
            return GetResource("Emby.SyncPlay.Web.client.css");
        }

        private static Stream GetResource(string name)
        {
            return typeof(Plugin).GetTypeInfo().Assembly.GetManifestResourceStream(name) ?? Stream.Null;
        }
    }
}
