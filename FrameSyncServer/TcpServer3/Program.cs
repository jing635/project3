using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TcpServer3
{
    internal class Session
    {
        public Socket Socket;
        public int UserId;
        public int RoomId;
        public string CharacterName1;
        public string CharacterName2;
        public int PlayerIndex = -1;

        public void Send(BaseMsg msg)
        {
            try { Socket.Send(Frame.Pack(msg)); }
            catch (Exception e) { Console.WriteLine("发送失败：" + e.Message); }
        }

        public void Close()
        {
            try { Socket.Shutdown(SocketShutdown.Both); } catch { }
            try { Socket.Close(); } catch { }
        }
    }

    internal class Room
    {
        public int RoomId;
        public int Seed;
        public List<Session> Players = new List<Session>();

        public bool IsFull { get { return Players.Count >= 2; } }

        // ================= 帧同步 =================
        private const int FrameIntervalMs = 1000 / 30;      // 30fps

        private readonly object frameLock = new object();
        private int readyMask;                              // bit0 / bit1 = 谁已经进战斗
        private int nextFrame;                              // 下一帧要发几
        private int lastTickMs;
        private readonly Dictionary<int, FrameInput[]> buffered = new Dictionary<int, FrameInput[]>();

        /// <summary>开一局时调一次（SendStart 里）</summary>
        public void InitFrames()
        {
            lock (frameLock)
            {
                readyMask = 0;
                nextFrame = 1;
                lastTickMs = 0;
                buffered.Clear();
            }
        }

        /// <summary>收到某个玩家对第 req.frame 帧的输入</summary>
        public void OnFrameInput(Session from, FrameInputReq req)
        {
            FrameDataNotify msg = null;

            lock (frameLock)
            {
                int idx = from.PlayerIndex;                 // 0 / 1
                if (idx != 0 && idx != 1) return;

                // 帧号防呆：太旧丢掉，太超前也丢掉
                if (req.frame < nextFrame - 30 || req.frame > nextFrame + 90) return;

                FrameInput[] slot;
                if (!buffered.TryGetValue(req.frame, out slot))
                {
                    slot = new FrameInput[2];
                    buffered[req.frame] = slot;
                }
                if (slot[idx] == null) slot[idx] = req.input;

                if ((readyMask & (1 << idx)) == 0)
                {
                    readyMask |= 1 << idx;
                    Console.WriteLine("[房间 " + RoomId + "] 玩家 " + idx + " 就位（readyMask=" + readyMask + "）");
                }

                if (readyMask != 3) return;                 // 还有人没进战斗，先不出帧

                int now = Environment.TickCount;
                if (lastTickMs == 0) lastTickMs = now;
                if (now - lastTickMs < FrameIntervalMs) return;

                lastTickMs = now;
                int f = nextFrame++;

                FrameInput[] cur;
                if (!buffered.TryGetValue(f, out cur)) cur = new FrameInput[2];

                // 清掉过期帧，防止字典涨
                List<int> stale = null;
                foreach (int k in buffered.Keys)
                {
                    if (k < f) { if (stale == null) stale = new List<int>(); stale.Add(k); }
                }
                if (stale != null) for (int i = 0; i < stale.Count; i++) buffered.Remove(stale[i]);

                msg = new FrameDataNotify { frame = f };
                for (int i = 0; i < 2; i++)
                {
                    FrameInput input = cur[i] != null ? cur[i] : new FrameInput();
                    input.playerIndex = i;                  // 以后端为准，防作弊
                    msg.inputs.Add(input);
                }
            }

            if (msg != null) SendFrameToAll(msg);
        }

        private void SendFrameToAll(FrameDataNotify msg)
        {
            // ↓ 换成你自己的"拿两个 session"的写法
            if (P1 != null) P1.Send(msg);
            if (P2 != null) P2.Send(msg);
        }
    }

    internal class Program
    {
        private const int Port = 8081;

        // roomId -> 房间
        private static readonly Dictionary<int, Room> Rooms = new Dictionary<int, Room>();
        private static readonly object RoomLock = new object();

        static void Main(string[] args)
        {
            Socket listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Any, Port));
            listener.Listen(100);

            Console.WriteLine("战斗服务器已启动，端口 " + Port + "，等待连接...");

            while (true)
            {
                Socket client = listener.Accept();
                client.NoDelay = true;

                Session session = new Session { Socket = client };
                Thread t = new Thread(() => HandleClient(session));
                t.IsBackground = true;
                t.Start();
            }
        }

        static void HandleClient(Session session)
        {
            byte[] buffer = new byte[64 * 1024];
            int len = 0;

            try
            {
                while (true)
                {
                    int n = session.Socket.Receive(buffer, len, buffer.Length - len, SocketFlags.None);
                    if (n <= 0) break;
                    len += n;

                    int msgId;
                    byte[] body;
                    while (Frame.TryUnpack(buffer, ref len, out msgId, out body))
                    {
                        try { HandleMessage(session, msgId, body); }
                        catch (Exception e) { Console.WriteLine("处理消息出错：" + e.Message); }
                    }
                }
            }
            catch (Exception e)
            {
                Console.WriteLine("连接异常：" + e.Message);
            }
            finally
            {
                LeaveRoom(session);
                try { session.Socket.Close(); } catch { }
            }
        }

        static void HandleMessage(Session session, int msgId, byte[] body)
        {
            switch (msgId)
            {
                case MsgId.ChooseCharacterReq: HandleChooseCharacter(session, body); break;
                case MsgId.FrameInputReq: HandleFrameInput(session, body); break;
                default: Console.WriteLine("战斗服收到未知消息号：" + msgId); break;
            }
        }

        static void HandleFrameInput(Session session, byte[] body)
        {
            FrameInputReq req = new FrameInputReq();
            req.Read(body);

            // ↓ 你服务器里 session 怎么找到 room 就怎么改
            Room room = session.Room;
            if (room == null) return;

            room.OnFrameInput(session, req);
        }
        static void HandleChooseCharacter(Session session, byte[] body)
        {
            ChooseCharacterReq req = new ChooseCharacterReq();
            req.Read(body);

            Session opponent = null;
            Room room;
            bool roomFull = false;

            lock (RoomLock)
            {
                if (!Rooms.TryGetValue(req.roomId, out room))
                {
                    room = new Room { RoomId = req.roomId, Seed = new Random().Next() };
                    Rooms[req.roomId] = room;
                    Console.WriteLine("[房间 " + req.roomId + "] 创建，随机种子 " + room.Seed);
                }

                // 同一条连接重复选人（点两次确认）：只更新角色，不重复占位、不重发开局
                if (room.Players.Contains(session))
                {
                    session.CharacterName1 = req.CharacterName1;
                    session.CharacterName2 = req.CharacterName2;
                    Console.WriteLine("[房间 " + req.roomId + "] 玩家 " + session.UserId
                        + " 重新选人：" + req.CharacterName1 + "、" + req.CharacterName2);
                    return;
                }

                if (room.IsFull)
                {
                    roomFull = true;
                }
                else
                {
                    session.UserId = req.userId;
                    session.RoomId = req.roomId;
                    session.CharacterName1 = req.CharacterName1;
                    session.CharacterName2 = req.CharacterName2;
                    session.PlayerIndex = room.Players.Count;   // 先到 = 0（左），后到 = 1（右）
                    room.Players.Add(session);

                    if (room.Players.Count == 2) opponent = room.Players[0];
                }
            }

            if (roomFull)
            {
                session.Send(new JoinBattleRes { code = 1, message = "房间已满" });
                Console.WriteLine("[房间 " + req.roomId + "] 已满，拒绝玩家 " + req.userId);
                return;
            }

            session.Send(new JoinBattleRes { code = 0, message = "已进入房间" });
            Console.WriteLine("[房间 " + req.roomId + "] 玩家 " + req.userId + " 进入，角色 "
                + req.CharacterName1 + "、" + req.CharacterName2 + "，当前 " + room.Players.Count + " 人");

            if (opponent == null)
            {
                Console.WriteLine("[房间 " + req.roomId + "] 等待对手选人…");
                return;
            }

            Console.WriteLine("[房间 " + req.roomId + "] 双方就位，开始战斗！");

            // 关键：谁的 1/2 就发谁自己的角色，对面固定放 3/4
            SendStart(opponent, room, session);
            SendStart(session, room, opponent);
        }

        static void LeaveRoom(Session session)
        {
            if (session.RoomId == 0) return;

            Session other = null;

            lock (RoomLock)
            {
                Room room;
                if (Rooms.TryGetValue(session.RoomId, out room))
                {
                    room.Players.Remove(session);

                    if (room.Players.Count == 0)
                    {
                        Rooms.Remove(session.RoomId);
                        Console.WriteLine("[房间 " + session.RoomId + "] 已解散");
                        return;
                    }

                    other = room.Players[0];
                }
            }

            if (other != null)
            {
                Console.WriteLine("[房间 " + session.RoomId + "] 对手掉线");
                other.Send(new EnemyLeftNotify { reason = "对手已离开" });
            }
        }

        static void SendStart(Session to, Room room, Session enemy)
        {
            to.Send(new ChooseCharacterRes
            {
                roomId = room.RoomId,
                playerIndex = to.PlayerIndex,
                randomSeed = room.Seed,
                CharacterName1 = to.CharacterName1,
                CharacterName2 = to.CharacterName2,
                CharacterName3 = enemy.CharacterName1,
                CharacterName4 = enemy.CharacterName2
            });

            InitFrames();

            Console.WriteLine("[房间 " + room.RoomId + "] → 玩家 " + to.UserId
                + "（index " + to.PlayerIndex + "） 我方 " + to.CharacterName1 + "/" + to.CharacterName2
                + " 敌方 " + enemy.CharacterName1 + "/" + enemy.CharacterName2);
        }
    }
}
