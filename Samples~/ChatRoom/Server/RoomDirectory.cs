using System;
using System.Collections.Generic;
using System.Linq;

namespace VoyageForge.Rpc.Transport.Samples.ChatRoom
{
    /// <summary>每次启动监听器都创建一个目录。按创建顺序分页，房号在本次运行期间稳定。</summary>
    internal sealed class RoomDirectory
    {
        internal const int PageSize = 4;
        private readonly List<string> names = new List<string>
            { "大厅", "游戏交流", "音乐分享", "周末计划", "开发讨论", "读书会" };
        private readonly IReadOnlyList<Session> sessions;

        internal RoomDirectory(IReadOnlyList<Session> sessions) => this.sessions = sessions;

        internal IEnumerable<ChatServerSession> Members(int id) =>
            sessions.OfType<ChatServerSession>().Where(s => s.IsConnected && s.RoomId == id);

        private RoomInfo Describe(int id) => new RoomInfo
            { Id = id, Page = (id - 1) / PageSize + 1, Name = names[id - 1], Online = Members(id).Count() };

        internal RoomPage List(int page)
        {
            int count = (names.Count + PageSize - 1) / PageSize;
            int number = Math.Max(1, Math.Min(page, count));
            int offset = (number - 1) * PageSize;
            return new RoomPage { Number = number, PageCount = count,
                Rooms = Enumerable.Range(offset + 1, Math.Min(PageSize, names.Count - offset)).Select(Describe).ToArray() };
        }

        internal RoomInfo Create(string name)
        {
            name = ValidateText(name, 32, "房间名");
            if (names.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("房间名已被使用。");
            names.Add(name);
            return Describe(names.Count);
        }

        internal RoomInfo Join(ChatServerSession peer, int id)
        {
            if (id < 1 || id > names.Count) throw new ArgumentException("房间不存在。");
            peer.RoomId = id;
            return Describe(id);
        }

        internal static string ValidateText(string value, int max, string label)
        {
            string text = value?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length > max)
                throw new ArgumentException($"{label}长度应为 1 至 {max} 个字符。");
            return text;
        }
    }
}
