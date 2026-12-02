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
        public async Task HeartbeatCompensatesOneWayDelayOnlyWhilePlaying()
        {
            var f = new Fixture();
            var host = f.Create();
            f.Clock.Now = f.Clock.Now.AddSeconds(1);
            var expectedTicks = f.Rooms.GetStatus("host").Room.PositionTicks;
            var heartbeat = State(host, 1);
            heartbeat.RoundTripTimeMs = 200;
            heartbeat.PositionTicks = expectedTicks - TimeSpan.FromMilliseconds(100).Ticks;
            f.Sink.Sent.Clear();

            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", heartbeat, Ct));
            Assert.Equal(0, Assert.Single(f.Rooms.GetStatus("host").Room.Members).DriftMs);
            Assert.DoesNotContain(f.Sink.Sent.Select(x => x.Data).OfType<SyncPlayCommand>(),
                command => command.Kind == "Nudge" || command.Kind == "Correct");

            heartbeat.ClientSequence++;
            heartbeat.PositionTicks -= TimeSpan.FromMilliseconds(200).Ticks;
            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", heartbeat, Ct));
            Assert.Equal(-200, Assert.Single(f.Rooms.GetStatus("host").Room.Members).DriftMs);
            var nudge = Assert.Single(f.Sink.Sent.Select(x => x.Data).OfType<SyncPlayCommand>());
            Assert.Equal("Nudge", nudge.Kind);

            var pause = State(host, 1);
            pause.Kind = "Pause";
            pause.PositionTicks = expectedTicks;
            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayControl", pause, Ct));
            heartbeat.ClientSequence++;
            heartbeat.PositionTicks = expectedTicks;
            heartbeat.IsPaused = true;
            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", heartbeat, Ct));
            Assert.Equal(0, Assert.Single(f.Rooms.GetStatus("host").Room.Members).DriftMs);
        }

        [Fact]
        public async Task HoldingWaitsForAnActiveReadyMemberAfterEveryoneTimesOut()
        {
            var f = new Fixture();
            var host = f.Create();
            var guest = await f.Rooms.JoinRoomAsync(host.Room.Code, User("guest"), Ct);
            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", State(guest, 1, true), Ct));
            var held = f.Rooms.GetStatus("host").Room;
            Assert.Equal("Holding", held.State);
            f.Sink.Sent.Clear();

            f.Clock.Now = f.Clock.Now.AddSeconds(new PluginConfiguration().ReconnectGraceSeconds + 1);
            await f.Rooms.ProcessMediaTransitionTimeoutsAsync(Ct);
            var timedOut = f.Rooms.GetStatus("host").Room;
            Assert.All(timedOut.Members, member => Assert.False(member.IsActive));
            Assert.Equal("Holding", timedOut.State);
            Assert.Equal(held.PositionTicks, timedOut.PositionTicks);

            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", State(host, 1), Ct));
            var resumed = f.Rooms.GetStatus("host").Room;
            Assert.True(resumed.IsCurrentMemberActive);
            Assert.Equal("Playing", resumed.State);
            var resume = Assert.Single(f.Sink.Sent.Select(x => x.Data).OfType<SyncPlayCommand>());
            Assert.Equal("Resume", resume.Kind);
        }

        [Fact]
        public async Task SeekWhileBufferingKeepsHoldingAndResumesFromTheNewPosition()
        {
            var f = new Fixture();
            var host = f.Rooms.CreateRoom(User("host"), 42, "Media", 0, true, null);
            var guest = await f.Rooms.JoinRoomAsync(host.Room.Code, User("guest"), Ct);
            var hostHeartbeat = State(host, 1);
            hostHeartbeat.IsPaused = true;
            hostHeartbeat.RoundTripTimeMs = 200;
            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", hostHeartbeat, Ct));
            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", State(guest, 1, true), Ct));
            var held = f.Rooms.GetStatus("host").Room;
            Assert.Equal("Holding", held.State);
            f.Sink.Sent.Clear();
            f.Clock.Now = f.Clock.Now.AddMilliseconds(250);

            var seek = State(host, 1);
            seek.Kind = "Seek";
            seek.PositionTicks = TimeSpan.FromSeconds(10).Ticks;
            seek.ClientUnixMs = f.Clock.UnixTimeMilliseconds - 100;
            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayControl", seek, Ct));

            var afterSeek = f.Rooms.GetStatus("host").Room;
            Assert.Equal("Holding", afterSeek.State);
            Assert.Equal(seek.PositionTicks, afterSeek.PositionTicks);
            Assert.Equal(held.Revision + 1, afterSeek.Revision);
            Assert.Equal(f.Clock.UnixTimeMilliseconds, afterSeek.ReferenceUnixMs);
            var guestMessages = f.Sink.Sent.Where(x => x.Session == "guest").Select(x => x.Data).ToArray();
            var command = Assert.Single(guestMessages.OfType<SyncPlayCommand>());
            Assert.Equal("Seek", command.Kind);
            Assert.Equal("Holding", command.State);
            Assert.Equal(seek.PositionTicks, command.PositionTicks);
            Assert.Equal(afterSeek.ReferenceUnixMs, command.ReferenceUnixMs);
            Assert.Equal(afterSeek.Revision, command.RoomRevision);
            var state = Assert.Single(guestMessages.OfType<RoomDto>());
            Assert.Equal("Holding", state.State);
            Assert.Equal(afterSeek.Revision, state.Revision);

            f.Clock.Now = f.Clock.Now.AddMilliseconds(250);
            var ready = State(guest, 2);
            ready.PositionTicks = seek.PositionTicks;
            Assert.True(await f.Rooms.ProcessSocketMessageAsync("SyncPlayHeartbeat", ready, Ct));
            var resumed = f.Rooms.GetStatus("host").Room;
            Assert.Equal("Playing", resumed.State);
            Assert.Equal(seek.PositionTicks, resumed.PositionTicks);
            var resume = Assert.Single(f.Sink.Sent.Where(x => x.Session == "guest").Select(x => x.Data)
                .OfType<SyncPlayCommand>(), x => x.Kind == "Resume");
            Assert.Equal(seek.PositionTicks, resume.PositionTicks);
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
