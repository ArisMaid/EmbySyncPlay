using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Emby.SyncPlay;
using Emby.SyncPlay.Api;
using Emby.SyncPlay.Core;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Services;
using Xunit;

public class CreateRoomApiTests
{
    public class Stub : DispatchProxy
    {
        public Func<MethodInfo, object[], object> Call;
        protected override object Invoke(MethodInfo method, object[] args) => Call(method,args);
    }
    static T Proxy<T>(Func<MethodInfo,object[],object> call) where T:class {
        var proxy=DispatchProxy.Create<T,Stub>();((Stub)(object)proxy).Call=call;return proxy;
    }
    class Clock:ISyncPlayClock {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
        public long UnixTimeMilliseconds => UtcNow.ToUnixTimeMilliseconds();
    }
    class Sink:ISyncPlayCommandSink {
        public Task SendAsync(string a,string b,object c,CancellationToken d)=>Task.CompletedTask;
    }
    [Fact]
    public void MissingPlaybackCreatesWaitingRoom() {
        var runtime=typeof(SyncPlayService).Assembly.GetType("Emby.SyncPlay.Runtime.SyncPlayRuntime");
        void Set(string name,object value)=>runtime.GetProperty(name).SetValue(null,value);
        var status=0;
        var response=Proxy<IResponse>((m,a)=>{if(m.Name=="set_StatusCode")status=(int)a[0];return null;});
        var session=new SessionInfo {Id="session",InternalDeviceId=42,UserId="user"};
        try {
            Set("Rooms",new RoomManager(new Clock(),new Sink(),()=>new PluginConfiguration()));
            Set("Sessions",Proxy<ISessionManager>((m,a)=>m.Name=="get_Sessions" ? new[]{session} : null));
            Set("Authorization",Proxy<IAuthorizationContext>((m,a)=>new AuthorizationInfo{DeviceId=42}));
            var service=new SyncPlayService {Request=Proxy<IRequest>((m,a)=>m.Name=="get_Response" ? response : null)};
            var result=Assert.IsType<JoinRoomResult>(service.Post(new CreateRoomRequest()));
            Assert.NotEqual(400,status);
            Assert.Equal(0,result.Room.ItemId);
            Assert.Equal("AwaitingHostPlayback",result.Room.MediaTransitionState);
            Assert.False(string.IsNullOrEmpty(result.MemberToken));
        } finally {Set("Rooms",null);Set("Sessions",null);Set("Authorization",null);}
    }

    [Fact]
    public async Task PostAndDeleteCloseRoomUseTheSameTokenAndCreatorChecks()
    {
        var routes = typeof(CloseRoomRequest).GetCustomAttributes<RouteAttribute>();
        Assert.Contains(routes, route => route.Path == "/SyncPlay/Rooms/{Code}/Close" && route.Verbs == "POST");
        Assert.Contains(routes, route => route.Path == "/SyncPlay/Rooms/{Code}" && route.Verbs == "DELETE");

        var runtime = typeof(SyncPlayService).Assembly.GetType("Emby.SyncPlay.Runtime.SyncPlayRuntime");
        void Set(string name, object value) => runtime.GetProperty(name).SetValue(null, value);
        var rooms = new RoomManager(new Clock(), new Sink(), () => new PluginConfiguration());
        var host = new SessionInfo { Id = "host", InternalDeviceId = 42, UserId = "host" };
        var guest = new SessionInfo { Id = "guest", InternalDeviceId = 43, UserId = "guest" };
        var deviceId = host.InternalDeviceId;
        try
        {
            Set("Rooms", rooms);
            Set("Sessions", Proxy<ISessionManager>((method, args) =>
                method.Name == "get_Sessions" ? new[] { host, guest } : null));
            Set("Authorization", Proxy<IAuthorizationContext>((method, args) =>
                new AuthorizationInfo { DeviceId = deviceId }));
            var service = new SyncPlayService { Request = Proxy<IRequest>((method, args) => null) };
            Func<CloseRoomRequest, object>[] closeHandlers = { service.Post, service.Delete };
            foreach (var close in closeHandlers)
            {
                var created = rooms.CreateRoom(new SessionDescriptor { SessionId = host.Id, UserId = host.UserId },
                    42, "Media", 0, false, null);
                var joined = await rooms.JoinRoomAsync(created.Room.Code,
                    new SessionDescriptor { SessionId = guest.Id, UserId = guest.UserId }, CancellationToken.None);
                var request = new CloseRoomRequest { Code = created.Room.Code, MemberToken = " " };
                Assert.Equal("Membership token is required.", Assert.Throws<ArgumentException>(() => close(request)).Message);

                deviceId = guest.InternalDeviceId;
                request.MemberToken = joined.MemberToken;
                Assert.Throws<UnauthorizedAccessException>(() => close(request));

                deviceId = host.InternalDeviceId;
                Assert.False(Assert.IsType<bool>(close(request)));
                Assert.NotNull(rooms.GetStatus(host.Id));
                request.MemberToken = created.MemberToken;
                Assert.True(Assert.IsType<bool>(close(request)));
                Assert.Null(rooms.GetStatus(host.Id));
                Assert.Null(rooms.GetStatus(guest.Id));
            }
        }
        finally
        {
            Set("Rooms", null);
            Set("Sessions", null);
            Set("Authorization", null);
        }
    }
}
