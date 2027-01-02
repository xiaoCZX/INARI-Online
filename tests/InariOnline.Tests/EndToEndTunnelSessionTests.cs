using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using InariOnline.Transport;
using Xunit;

namespace InariOnline.Tests
{
    /// <summary>
    /// 端到端：HostSession/ClientSession → HostPacketAdapter/ClientPacketAdapter → 回环泵 → 真实回环 UDP → LiteNetLib → 对端。
    /// 覆盖 M3（隧道）+ M4（会话/协议）整条链路，不依赖 Unity/Steam。
    /// </summary>
    public class EndToEndTunnelSessionTests
    {
        private const ulong HostSteam = 76561190000000101UL;
        private const ulong GuestSteam = 76561190000000102UL;
        private const ulong LobbyId = 0xABCDEF01UL;
        private const ulong Nonce = 0x1234567890ABCDEFUL;
        private const uint BuildHash = 0x09F6C2EDu;
        private static readonly byte[] Tag = PumpHello.TagFromHex("242d918f09f6c2ed");

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Full_Stack_Tunnel_To_Session_Handshake_Input_And_Snapshots(bool challenge)
        {
            var network = new InMemorySnsNetwork(HostSteam);
            var listener = network.CreateHostListener(HostSteam);
            var hostGame = new StubHostGame();
            var validator = new DelegatePumpHandshakeValidator(req =>
            {
                if (req.RemoteSteamId != GuestSteam) return PumpValidationResult.Reject(PumpRejectReason.NotMember, "not member");
                if (req.Hello.LobbyId != LobbyId || req.Hello.SessionNonce != Nonce) return PumpValidationResult.Reject(PumpRejectReason.StaleSession, "stale");
                if (!req.Hello.GameFingerprintTag.SequenceEqual(Tag)) return PumpValidationResult.Reject(PumpRejectReason.GameBuildMismatch, "build");
                if (!string.Equals(req.Hello.ModVersion, GameBuildCatalog.WireCompatibleVersion, StringComparison.Ordinal)) return PumpValidationResult.Reject(PumpRejectReason.VersionMismatch, "mod");
                return PumpValidationResult.Accept(new PlayerIdValue(1));
            });
            var hostPump = new HostPump(listener, validator, 2);
            var hostTransport = new LiteNetTransport();
            var hostAdapter = new HostPacketAdapter(hostTransport, hostPump);
            var hostSession = new HostSession(hostAdapter, hostGame, new HostOptions
            {
                MaxPlayers = 2,
                TickRate = 60,
                SnapshotHz = 20,
                GameBuildHash = BuildHash,
                SupportsBossChallenge = challenge,
                Rules = SessionRules.FromOptions(2, DeathMode.RespawnAtLastRespawnPoint, CoopRuleDefaults.CreatePenalty(), CoopRuleDefaults.CreateCatchUp(), new CoopBalanceOptions())
            });

            // 先启动 HostPump 所需顺序：HostPump 需要 LNL 端口，LNL StartHost 需要 token source（HostPump）
            hostTransport.StartHost(hostPump);
            hostPump.AttachLiteNet(new IPEndPoint(IPAddress.Loopback, hostTransport.LocalPort));

            // 客人侧
            var link = network.Connect(GuestSteam, HostSteam);
            var hello = new PumpHello
            {
                LobbyId = LobbyId, SessionNonce = Nonce, ClientNonce = 7,
                GameFingerprintTag = Tag, ModVersion = GameBuildCatalog.WireCompatibleVersion
            };
            Assert.Equal("0.1.0", hello.ModVersion);
            Assert.Equal("0.1.1", GameBuildCatalog.ProductVersion);
            var clientPump = new ClientPump(link, hello);
            var clientTransport = new LiteNetTransport();
            clientTransport.StartClient();
            var clientAdapter = new ClientPacketAdapter(clientTransport, clientPump);
            var clientGame = new StubClientGame();
            var clientSession = new ClientSession(clientAdapter, clientGame, new ClientOptions
            {
                GameBuildHash = BuildHash, InputRedundancy = 3, SupportsBossChallenge = challenge
            });
            clientSession.Joined += clientPump.CompleteJoin;
            clientPump.Opened += (pid, token) =>
            {
                Assert.Equal((byte)1, pid.Value);
                clientTransport.Connect("127.0.0.1", clientPump.ListenPort, token);
            };

            void PumpOnce()
            {
                hostAdapter.Poll();
                clientAdapter.Poll();
                hostSession.Tick(1f / 60f);
                clientSession.Tick(1f / 60f);
            }

            bool WaitFor(Func<bool> cond, int timeoutMs, string what)
            {
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    PumpOnce();
                    if (cond()) return true;
                    Thread.Sleep(2);
                }
                PumpOnce();
                return cond();
            }

            try
            {
                Assert.Equal(3, (int)PumpProtocol.Version);
                // 1) 泵握手 → LNL 连接 → ClientSession 自动发 JoinRequest → HostSession 回 JoinAccepted
                Assert.True(WaitFor(() => clientSession.State == SessionState.Lobby, 8000, "lobby"),
                    $"did not reach lobby: pump={clientPump.State} reject={clientPump.RejectReason} session={clientSession.State} handler={clientGame.Ended.FirstOrDefault().Message}");
                Assert.Equal((byte)1, clientSession.LocalPlayerId);
                Assert.Equal(1, hostSession.JoinedPlayerCount);
                Assert.Equal(new byte[] { 1 }, hostGame.Joined.ToArray());

                SystemChatMsg notice = null;
                clientSession.SystemChatReceived += message => notice = message;
                hostSession.BroadcastSystemChat(new SystemChatMsg { Key = "chat.system.player_joined", Args = new[] { "ニア" } });
                Assert.True(WaitFor(() => notice != null, 3000, "system chat"));
                Assert.Equal("chat.system.player_joined", notice.Key);
                Assert.Equal("ニア", Assert.Single(notice.Args));

                // 2) Ready → BeginLoad → 自动 LoadComplete → StartSession + 基线
                clientSession.SetReady(true);
                Assert.True(WaitFor(() => hostSession.TryGetPeer(1, out var p) && p.Ready, 3000, "ready"));
                string scene = challenge ? "Scene_BossChallenge_1" : "E2E_Scene";
                Assert.True(hostSession.BeginLoad(scene, challenge ? BossChallengeRound.ChallengeMode : BossChallengeRound.StoryMode));
                Assert.True(WaitFor(() => hostSession.State == SessionState.InGame && clientSession.State == SessionState.InGame && clientSession.BaselinesApplied >= 1, 8000, "ingame"),
                    $"host={hostSession.State} client={clientSession.State} loaded={clientGame.LoadedScenes.Count} baselines={clientSession.BaselinesApplied} begins={clientSession.BaselineBeginsReceived} chunks={clientSession.BaselineChunksReceived} ends={clientSession.BaselineEndsReceived} err={clientSession.LastBaselineError}");
                Assert.Equal(1, clientSession.BaselinesApplied);
                Assert.Equal(hostGame.Baseline, clientGame.Baselines.Single());
                Assert.Equal(1, clientSession.LocalPlayerId);
                Assert.Equal(challenge, clientSession.IsBossChallenge);
                Assert.Equal(scene, Assert.Single(clientGame.LoadedScenes));
                if (challenge)
                {
                    BossChallengeState? result = null;
                    clientSession.BossChallengeStateReceived += message => result = message;
                    hostSession.BroadcastBossChallengeState(new BossChallengeState(hostSession.RoundId,
                        BossChallengeFlags.Started, 2, 1, 13, 1f, 300f, 500f, 10f, 35f, 0f));
                    Assert.True(WaitFor(() => result.HasValue, 3000, "challenge state"));
                    Assert.Equal(2, result.Value.Phase);
                }

                // 3) 输入：客人按住右 + 跳，经真实隧道到达房主 InputBuffer 并成为快照 ack
                clientGame.NextInput = new InputSample { MoveX = 32767, Buttons = InputButtons.Jump };
                Assert.True(WaitFor(() => hostGame.Applied.Any(a => a.Player == 1 && a.Sample.MoveX == 32767 && (a.Sample.Buttons & InputButtons.Jump) != 0), 8000, "input"),
                    $"host did not apply input; applied={hostGame.Applied.Count} frames={clientSession.InputFramesSent} state={hostSession.State}");
                Assert.True(WaitFor(() => clientGame.Snapshots.Any(s => s.LastProcessedInputSeq > 0 && s.Players.Any(p => p.PlayerId == 1 && p.PosX > 0.1f)), 8000, "snapshots"),
                    $"client snapshots={clientSession.SnapshotsReceived} hostSent={hostSession.SnapshotsSent}");
                var last = clientGame.Snapshots.Last(s => s.LastProcessedInputSeq > 0);
                Assert.Equal(2, last.Players.Length);
                Assert.True(last.LastProcessedInputSeq > 0);
                Assert.Contains(last.Players, p => p.PlayerId == 1 && p.PosX > 0.1f);
                Assert.True(clientSession.RttMs >= 0);
            }
            finally
            {
                try { clientSession.Dispose(); } catch { }
                try { hostSession.Dispose(); } catch { }
                try { clientPump.Dispose(); } catch { }
                try { clientTransport.Dispose(); } catch { }
                try { hostPump.Dispose(); } catch { }
                try { hostTransport.Dispose(); } catch { }
                try { listener.Dispose(); } catch { }
            }
        }
    }
}
