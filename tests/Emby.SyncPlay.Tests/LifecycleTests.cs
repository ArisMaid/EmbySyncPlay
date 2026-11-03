using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.SyncPlay.Core;
using Xunit;

namespace Emby.SyncPlay.Tests
{
    public sealed class LifecycleTests
    {
        private static readonly CancellationToken Ct = CancellationToken.None;
        private static SessionDescriptor User(string id) => new SessionDescriptor { SessionId = id, UserId = id };
        private sealed class Clock : ISyncPlayClock
        {
            public DateTimeOffset Now = DateTimeOffset.Parse("2026-11-03T00:00:00Z");
            public DateTimeOffset UtcNow => Now;
            public long UnixTimeMilliseconds => Now.ToUnixTimeMilliseconds();
        }
        private sealed class Sink : ISyncPlayCommandSink
        {
            public ConcurrentQueue<(string Session, object Data)> Sent = new ConcurrentQueue<(string, object)>();
            public Task SendAsync(string session, string kind, object data, CancellationToken cancellationToken)
            {
                Sent.Enqueue((session, data));
                return Task.CompletedTask;
            }
        }
        private sealed class Fixture
        {
            public Clock Clock = new Clock();
            public Sink Sink = new Sink();
            public RoomManager Rooms;
            public Fixture() { Rooms = new RoomManager(Clock, Sink, () => new PluginConfiguration { MaxMembersPerRoom = 2 }); }
            public JoinRoomResult Create(string id = "host") => Rooms.CreateRoom(User(id), 42, "Media", 0, false, null);
        }
        private static SyncPlaySocketEnvelope State(JoinRoomResult room, long sequence, bool buffering = false) =>
            new SyncPlaySocketEnvelope { MemberToken = room.MemberToken, RoomCode = room.Room.Code,
                ClientInstanceId = "page", ClientSequence = sequence, MediaEpoch = room.Room.MediaEpoch,
                ItemId = room.Room.ItemId, IsActive = true, IsReady = !buffering, IsBuffering = buffering };

        [Fact]
        public async Task SameRoomJoinIsIdempotentAndFullRoomKeepsOriginalMembership()
        {
            var f = new Fixture();
            var a = f.Create("a");
            var again = await f.Rooms.JoinRoomAsync(a.Room.Code, User("a"), Ct);
            Assert.Equal(a.MemberToken, again.MemberToken);
            Assert.NotNull(f.Rooms.GetStatus("a"));
            var b = f.Create("b");
            await f.Rooms.JoinRoomAsync(b.Room.Code, User("guest"), Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Rooms.JoinRoomAsync(b.Room.Code, User("a"), Ct));
            Assert.Equal(a.MemberToken, f.Rooms.GetStatus("a").MemberToken);
            Assert.NotNull(f.Rooms.GetRoom(a.Room.Code, "a"));
        }

        [Fact]
        public async Task ConcurrentRejoinsDoNotCreateExtraMemberships()
        {
            var f = new Fixture();
            var host = f.Create();
            var joins = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() =>
                f.Rooms.JoinRoomAsync(host.Room.Code, User("guest"), Ct))));
            Assert.Single(joins.Select(join => join.MemberToken).Distinct());
            Assert.Equal(2, f.Rooms.GetStatus("host").Room.MemberCount);
            Assert.Equal(joins[0].MemberToken, f.Rooms.GetStatus("guest").MemberToken);
        }

        [Fact]
        public async Task SessionRoomEpochAndRetiredTokenBoundariesRemainEnforced()
        {
            var f = new Fixture();
            var host = f.Create();
            var ev = State(host, 1);
            Assert.False(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", ev, Ct, "other"));
            ev.RoomCode = "wrong";
            Assert.False(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", ev, Ct, "host"));
            ev.RoomCode = host.Room.Code; ev.ItemId = 99;
            Assert.False(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", ev, Ct, "host"));
            ev.ItemId = 42; ev.MediaEpoch = 99;
            Assert.False(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", ev, Ct, "host"));
            var next = f.Create();
            Assert.False(f.Rooms.LeaveRoom("host", host.MemberToken));
            Assert.False(f.Rooms.CloseRoom(next.Room.Code, "host", false, host.MemberToken));
            Assert.Equal(next.MemberToken, f.Rooms.GetStatus("host").MemberToken);
        }

        [Fact]
        public async Task StateOrderingIsIndependentOfControlOrdering()
        {
            var f = new Fixture();
            var host = f.Create();
            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", State(host, 20), Ct));
            Assert.False(await f.Rooms.ProcessSocketMessageAsync("SyncPlayBuffering", State(host, 10, true), Ct));
            var control = State(host, 1); control.Kind = "Pause"; control.IsPaused = true;
            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayControl", control, Ct));
            Assert.Equal("Paused", f.Rooms.GetStatus("host").Room.State);
            Assert.False(await f.Rooms.ProcessSocketMessageAsync("SyncPlayControl", control, Ct));
        }

        [Fact]
        public async Task HeartbeatCanEnterAndReleaseBufferingWithSharedFutureAnchor()
        {
            var f = new Fixture();
            var host = f.Create();
            await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", State(host, 1, true), Ct);
            Assert.Equal("Holding", f.Rooms.GetStatus("host").Room.State);
            await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", State(host, 2), Ct);
            var room = f.Rooms.GetStatus("host").Room;
            var resume = f.Sink.Sent.Select(x => x.Data).OfType<SyncPlayCommand>().Last(x => x.Kind == "Resume");
            Assert.Equal("Playing", room.State);
            Assert.True(room.ReferenceUnixMs > f.Clock.UnixTimeMilliseconds);
            Assert.Equal(f.Clock.UnixTimeMilliseconds, room.ServerUnixMs);
            Assert.Equal(resume.ExecuteAtUnixMs, room.ReferenceUnixMs);
            Assert.Equal(resume.ReferenceUnixMs, room.ReferenceUnixMs);
        }

        [Fact]
        public async Task DisconnectedBufferingMemberStopsBlockingAndCanReturn()
        {
            var f = new Fixture();
            var host = f.Create();
            var guest = await f.Rooms.JoinRoomAsync(host.Room.Code, User("guest"), Ct);
            await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", State(guest, 1), Ct);
            await f.Rooms.ProcessSocketMessageAsync("SyncPlayBuffering", State(guest, 2, true), Ct);
            f.Clock.Now = f.Clock.Now.AddSeconds(6);
            await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", State(host, 1), Ct);
            await f.Rooms.ProcessMediaTransitionTimeoutsAsync(Ct);
            var room = f.Rooms.GetStatus("host").Room;
            Assert.Equal("Playing", room.State);
            Assert.False(room.Members.Single(member => !member.IsCreator).IsActive);
            await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", State(guest, 3), Ct);
            Assert.True(f.Rooms.GetStatus("guest").Room.IsCurrentMemberActive);
        }

        [Fact]
        public async Task PushesCarryOnlyTheirRecipientsMembershipToken()
        {
            var f = new Fixture();
            var host = f.Create();
            var guest = await f.Rooms.JoinRoomAsync(host.Room.Code, User("guest"), Ct);
            foreach (var message in f.Sink.Sent)
            {
                var token = message.Session == "host" ? host.MemberToken : guest.MemberToken;
                if (message.Data is RoomDto room) { Assert.Equal(token, room.MemberToken); }
                if (message.Data is SyncPlayCommand command)
                {
                    Assert.Equal(token, command.MemberToken);
                    Assert.Equal(host.Room.Code, command.RoomCode);
                }
            }
        }
    }
}
