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
}
