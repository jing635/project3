using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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

        // 积压上限：512 帧 ≈ 17 秒。超了说明这个客户端已经废了
        private readonly BlockingCollection<byte[]> sendQueue =
            new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>(), 512);

        private Thread writer;

        public void Start()
        {
            writer = new Thread(WriteLoop) { IsBackground = true };
            writer.Start();
        }

        /// <summary>只入队，永不阻塞调用方（帧线程调这个）</summary>
        public void Send(BaseMsg msg)
        {
            byte[] data;
            try { data = Frame.Pack(msg); }
            catch { return; }

            if (!sendQueue.TryAdd(data))
            {
                Console.WriteLine("发送队列积压超过 512 包，断开 " + UserId);
                Close();
            }
        }

        private void WriteLoop()
        {
            try
            {
                foreach (byte[] data in sendQueue.GetConsumingEnumerable())
                {
                    int off = 0;
                    while (off < data.Length)
                    {
                        int n = Socket.Send(data, off, data.Length - off, SocketFlags.None);
                        if (n <= 0) return;
                        off += n;
                    }
                }
            }
            catch { }
            finally { Close(); }
        }

        public void Close()
        {
            try { sendQueue.CompleteAdding(); } catch { }
            try { Socket.Shutdown(SocketShutdown.Both); } catch { }
            try { Socket.Close(); } catch { }
        }
    }

    internal class Room
    {
        public int RoomId;
        public int Seed;
        private readonly List<Session> Players = new List<Session>();
        private readonly object playerLock = new object();

        public DateTime LastActive = DateTime.UtcNow;

        public int PlayerCount { get { lock (playerLock) return Players.Count; } }
        public bool IsFull { get { lock (playerLock) return Players.Count >= 2; } }
        public bool Contains(Session s) { lock (playerLock) return Players.Contains(s); }
        public Session[] SnapshotPlayers() { lock (playerLock) return Players.ToArray(); }

        /// <summary>加入房间；返回分配到的 PlayerIndex，已满返回 -1</summary>
        /// <summary>
        /// 加入房间。index 由大厅匹配时下发（0 = 左，1 = 右），被对方占了就取另一边。
        /// 返回分配到的 PlayerIndex，已满返回 -1。
        /// </summary>
        public int AddPlayer(Session s, int wantIndex)
        {
            lock (playerLock)
            {
                if (Players.Count >= 2) return -1;

                int idx = (wantIndex == 0 || wantIndex == 1) ? wantIndex : Players.Count;
                for (int i = 0; i < Players.Count; i++)
                {
                    if (Players[i].PlayerIndex == idx) { idx = 1 - idx; break; }
                }

                s.PlayerIndex = idx;
                Players.Add(s);
                return s.PlayerIndex;
            }
        }

        public void RemovePlayer(Session s) { lock (playerLock) Players.Remove(s); }

        public Session FirstPlayer
        {
            get { lock (playerLock) return Players.Count > 0 ? Players[0] : null; }
        }

        // ================= 加载进度 =================
        private readonly int[] loadingProgress = new int[2];
        private readonly object progressLock = new object();

        // ================= 帧同步 =================
        private readonly object frameLock = new object();
        private int readyMask;                 // bit0 / bit1 = 谁已经进战斗
        private int nextFrame;                 // 下一帧要发几
        private readonly Dictionary<int, FrameInput[]> buffered = new Dictionary<int, FrameInput[]>();

        /// <summary>双方都选完人时调一次</summary>
        public void InitFrames()
        {

            lock (frameLock)
            {
                roundReadyMask = 0;
                readyMask = 0;
                nextFrame = 1;
                buffered.Clear();
            }

            lock (progressLock)          // ← 新增
            {
                loadingProgress[0] = 0;
                loadingProgress[1] = 0;
            }
            Console.WriteLine("[房间 " + RoomId + "] 帧同步就绪，等双方进战斗");
        }

        /// <summary>有人掉线：停帧</summary>
        public void ResetReady()
        { 
            lock (frameLock)
            {
                roundReadyMask = 0;
                readyMask = 0;
                buffered.Clear();
            }
        }

        /// <summary>只负责存输入，不推进帧</summary>
        public void OnFrameInput(Session from, FrameInputReq req)
        {
            lock (frameLock)
            {
                LastActive = DateTime.UtcNow;
                int idx = from.PlayerIndex;
                if (idx != 0 && idx != 1) return;

                // 帧号防呆：太旧丢掉，太超前也丢掉
                if (req.frame < nextFrame - 10 || req.frame > nextFrame + 120) return;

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
                    Console.WriteLine("[房间 " + RoomId + "] 玩家 " + idx
                        + " 进入战斗（readyMask=" + readyMask + "）");
                }
            }
        }

        /// <summary>全局帧循环每 1/30 秒调一次：出下一帧，有输入就带，没到补空</summary>
        public void EmitFrame()
        {
            FrameDataNotify msg;

            lock (frameLock)
            {
                if (readyMask != 3) return;         // 还有人没进战斗

                int f = nextFrame++;

                FrameInput[] cur;
                if (!buffered.TryGetValue(f, out cur)) cur = new FrameInput[2];
                buffered.Remove(f);

                // 清掉比这一帧更旧的（对方一直没交的），防止字典涨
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
                    input.playerIndex = i;              // 以后端为准
                    msg.inputs.Add(input);
                }
            }

            SendFrameToAll(msg);
        }

        private void SendFrameToAll(FrameDataNotify msg)
        {
            // 快照一份，避免别的线程正在改 Players
            Session[] list;
            try { list = SnapshotPlayers(); }
            catch { return; }

            for (int i = 0; i < list.Length; i++)
                if (list[i] != null) list[i].Send(msg);
        }

        public void OnLoadingProgress(Session from, int progress)
        {
            LastActive = DateTime.UtcNow;
            int idx = from.PlayerIndex;
            if (idx != 0 && idx != 1) return;

            if (progress < 0) progress = 0;
            if (progress > 100) progress = 100;

            Session[] list;
            LoadingProgressRes msg;

            lock (progressLock)
            {
                loadingProgress[idx] = progress;

                msg = new LoadingProgressRes
                {
                    leftProgress = loadingProgress[0],
                    rightProgress = loadingProgress[1]
                };

                list = SnapshotPlayers();
            }

            // 每次都把"两边最新进度"推给双方，谁变了谁就用得上
            for (int i = 0; i < list.Length; i++)
                if (list[i] != null) list[i].Send(msg);
        }

        // ================= 回合边界（服务端裁决） =================
        private int roundReadyMask;

        /// <summary>某个玩家"本轮加载完了"。两边都到 → 停帧、清进度、广播本轮起始帧</summary>
        public void OnRoundReady(Session from)
        {
            int startFrame;

            lock (frameLock)
            {
                LastActive = DateTime.UtcNow;
                int idx = from.PlayerIndex;
                if (idx != 0 && idx != 1) return;
                if ((roundReadyMask & (1 << idx)) != 0) return;   // 同一个人重复报，忽略

                roundReadyMask |= 1 << idx;
                if (roundReadyMask != 3) return;

                roundReadyMask = 0;
                readyMask = 0;              // 停帧，等两边按新的起始帧重新交输入
                buffered.Clear();
                startFrame = nextFrame;     // 这一帧就是本轮的第一帧（帧号保持连续，不归零）

                lock (progressLock)
                {
                    loadingProgress[0] = 0;
                    loadingProgress[1] = 0;
                }
            }

            Console.WriteLine("[房间 " + RoomId + "] 双方就绪，本轮从第 " + startFrame + " 帧开始");

            Session[] list = SnapshotPlayers();
            RoundStartNotify msg = new RoundStartNotify { frame = startFrame };
            for (int i = 0; i < list.Length; i++)
                if (list[i] != null) list[i].Send(msg);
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

            Thread frameThread = new Thread(FrameLoop);
            frameThread.IsBackground = true;
            frameThread.Start();

            Console.WriteLine("战斗服务器已启动，端口 " + Port + "，等待连接...");

            while (true)
            {
                Socket client = listener.Accept();
                client.NoDelay = true;

                Session session = new Session { Socket = client };
                session.Start();
                Thread t = new Thread(() => HandleClient(session));
                t.IsBackground = true;
                t.Start();
            }
        }

        /// <summary>全局帧循环：30Hz 给所有房间出帧</summary>
        static void FrameLoop()
        {
            var sw = Stopwatch.StartNew();
            double nextMs = 0;
            int tick = 0;

            while (true)
            {
                nextMs += 1000.0 / 30;
                double wait = nextMs - sw.Elapsed.TotalMilliseconds;
                if (wait > 1) Thread.Sleep((int)wait);
                else if (wait < -200) nextMs = sw.Elapsed.TotalMilliseconds;

                tick++;

                // ① 出帧
                Room[] snapshot;
                lock (RoomLock) snapshot = new List<Room>(Rooms.Values).ToArray();

                for (int i = 0; i < snapshot.Length; i++)
                {
                    try { snapshot[i].EmitFrame(); }
                    catch (Exception e) { Console.WriteLine("[帧循环] 出帧出错：" + e.Message); }
                }

                // ② 每秒扫一次空房间
                if (tick % 30 == 0) SweepRooms();
            }
        }

        static void SweepRooms()
        {
            List<int> dead = null;

            lock (RoomLock)
            {
                foreach (KeyValuePair<int, Room> kv in Rooms)
                {
                    bool empty = kv.Value.PlayerCount == 0;
                    bool idle = (DateTime.UtcNow - kv.Value.LastActive).TotalSeconds > 120;

                    if (empty || idle)
                    {
                        if (dead == null) dead = new List<int>();
                        dead.Add(kv.Key);
                    }
                }

                if (dead != null)
                {
                    for (int i = 0; i < dead.Count; i++)
                    {
                        Rooms.Remove(dead[i]);
                        Console.WriteLine("[房间 " + dead[i] + "] 空闲回收");
                    }
                }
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
                    if (len >= buffer.Length)
                    {
                        Console.WriteLine("单条消息超过缓冲区，断开连接");
                        break;
                    }

                    int n = session.Socket.Receive(buffer, len, buffer.Length - len, SocketFlags.None);
                    if (n <= 0) break;
                    len += n;

                    int msgId;
                    byte[] body;
                    bool fatal = false;

                    while (Frame.TryUnpack(buffer, ref len, out msgId, out body, out fatal))
                    {
                        try { HandleMessage(session, msgId, body); }
                        catch (Exception e) { Console.WriteLine("处理消息出错：" + e.Message); }
                    }

                    if (fatal)
                    {
                        Console.WriteLine("收到非法包长度，断开连接：" + session.UserId);
                        break;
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
                case MsgId.LoadingProgressReq: HandleLoadingProgress(session, body); break;
                case MsgId.RoundStartReq: HandleRoundStart(session); break;
                default: Console.WriteLine("战斗服收到未知消息号：" + msgId); break;
            }
        }
        
        static void HandleRoundStart(Session session)
        {
            Room room;
            lock (RoomLock)
            {
                if (session.RoomId == 0) return;
                if (!Rooms.TryGetValue(session.RoomId, out room)) return;
            }
            if (session.PlayerIndex < 0) return;

            room.OnRoundReady(session);
        }

        static void HandleFrameInput(Session session, byte[] body)
        {
            FrameInputReq req = new FrameInputReq();
            req.Read(body);

            Room room;
            lock (RoomLock)
            {
                if (session.RoomId == 0) return;
                if (!Rooms.TryGetValue(session.RoomId, out room)) return;
            }

            room.OnFrameInput(session, req);
        }

        static void HandleLoadingProgress(Session session, byte[] body)
        {
            LoadingProgressReq req = new LoadingProgressReq();
            req.Read(body);

            Room room;
            lock (RoomLock)
            {
                if (session.RoomId == 0) return;
                if (!Rooms.TryGetValue(session.RoomId, out room)) return;
            }

            room.OnLoadingProgress(session, req.progress);
        }

        static void HandleChooseCharacter(Session session, byte[] body)
        {
            ChooseCharacterReq req = new ChooseCharacterReq();
            req.Read(body);

            bool bothIn = false;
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
                if (room.Contains(session))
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
                    // 边由大厅匹配时定好（0 左 / 1 右），战斗服只认这个
                    if (room.AddPlayer(session, req.playerIndex) < 0) { roomFull = true; }
                    if (room.PlayerCount == 2) bothIn = true;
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
                + req.CharacterName1 + "、" + req.CharacterName2 + "，当前 " + room.PlayerCount + " 人");

            if (!bothIn)
            {
                Console.WriteLine("[房间 " + req.roomId + "] 等待对手选人…");
                return;
            }

            Console.WriteLine("[房间 " + req.roomId + "] 双方就位，开始战斗！");

            room.InitFrames();

            // 只发一份内容，两个人收到的完全一样 → 两边画面一致
            SendStart(room);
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
                    room.RemovePlayer(session);
                    room.ResetReady();

                    if (room.PlayerCount == 0)
                    {
                        Rooms.Remove(session.RoomId);
                        Console.WriteLine("[房间 " + session.RoomId + "] 已解散");
                        return;
                    }

                    other = room.FirstPlayer;
                }
            }

            if (other != null)
            {
                Console.WriteLine("[房间 " + session.RoomId + "] 对手掉线");
                other.Send(new EnemyLeftNotify { reason = "对手已离开" });
            }
        }

        /// <summary>
        /// 开局：给房间里两个人发同一份选人结果。
        /// 1/2 = 左边（playerIndex 0）的首发/替补，3/4 = 右边（playerIndex 1）的首发/替补。
        /// 两边收到的内容一模一样，所以两个客户端看到的是同一幅画面（不镜像）。
        /// </summary>
        static void SendStart(Room room)
        {
            Session left = null;
            Session right = null;
            foreach (Session s in room.SnapshotPlayers())
            {
                if (s.PlayerIndex == 0) left = s;
                else if (s.PlayerIndex == 1) right = s;
            }
            if (left == null || right == null)
            {
                Console.WriteLine("[房间 " + room.RoomId + "] 两边的 playerIndex 没配齐，先不发开局");
                return;
            }
            ChooseCharacterRes res = new ChooseCharacterRes
            {
                roomId = room.RoomId,
                randomSeed = room.Seed,
                CharacterName1 = left.CharacterName1,
                CharacterName2 = left.CharacterName2,
                CharacterName3 = right.CharacterName1,
                CharacterName4 = right.CharacterName2
            };
            left.Send(res);
            right.Send(res);
            Console.WriteLine("[房间 " + room.RoomId + "] 开局：左 " + left.UserId
                + "（" + left.CharacterName1 + "/" + left.CharacterName2 + "） vs 右 " + right.UserId
                + "（" + right.CharacterName1 + "/" + right.CharacterName2 + "）");
        }
    }
}
