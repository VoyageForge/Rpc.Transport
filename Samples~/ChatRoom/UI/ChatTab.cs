using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using UnityEngine.UIElements;
using VoyageForge.Rpc.Transport.Tcp;

namespace VoyageForge.Rpc.Transport.Samples.ChatRoom
{
    /// <summary>一个标签独占一条 TCP 会话、一棵 UXML 视图树以及自己的页码、草稿和收件记录。</summary>
    internal sealed class ChatTab : IDisposable
    {
        internal VisualElement View { get; }
        internal Button TabButton { get; }
        private readonly string nickname;
        private readonly ChatClientSession session = new ChatClientSession();
        private readonly Queue<(int Room, string Sender, string Text)> history = new Queue<(int, string, string)>();
        private IChatRoomsApi Api => session.Remote<IChatRoomsApi>();
        private readonly TextField roomName, draft;
        private readonly ScrollView messages;
        private int page = 1, totalPages = 1, joined;
        private bool disposed, busy;

        internal ChatTab(string nickname, VisualElement view, Action<ChatTab> select, Action<ChatTab> close)
        {
            this.nickname = nickname;
            View = view;
            View.AddToClassList("client-page");
            TabButton = new Button(() => select(this)) { text = nickname };
            TabButton.AddToClassList("tab");
            roomName = View.Q<TextField>("room-name");
            draft = View.Q<TextField>("draft");
            messages = View.Q<ScrollView>("messages");
            View.Q<Button>("close-client").clicked += () => close(this);
            View.Q<Button>("refresh").clicked += () => Run(() => LoadPage(page));
            View.Q<Button>("previous").clicked += () => Run(() => LoadPage(page - 1));
            View.Q<Button>("next").clicked += () => Run(() => LoadPage(page + 1));
            View.Q<Button>("create").clicked += () => Run(CreateRoom);
            View.Q<Button>("send").clicked += () => Run(Send);
            session.MessageReceived += Receive;
            session.Terminated += OnSessionClosed;
        }

        internal void Connect(IPEndPoint endpoint) => Run(async () =>
        {
            Status("正在连接…");
            await session.ConnectAsync(endpoint, new ChatHello { DisplayName = nickname });
            if (disposed) return;
            await LoadPage(1);
            if (!disposed) Status("已连接");
        });

        private void OnSessionClosed(string reason)
        {
            if (!disposed)
            {
                Status("连接已关闭 · " + reason);
                SetControls();
            }
        }

        internal void SetSelected(bool selected)
        {
            View.style.display = selected ? DisplayStyle.Flex : DisplayStyle.None;
            TabButton.EnableInClassList("selected", selected);
        }

        private void Status(string text) => View.Q<Label>("status").text = text;

        private async void Run(Func<Task> action)
        {
            if (busy || disposed) return;
            busy = true;
            SetControls();
            try
            {
                await action();
            }
            catch (Exception e)
            {
                if (!disposed) Status(e.Message);
            }
            finally
            {
                busy = false;
                if (!disposed) SetControls();
            }
        }

        private void SetControls()
        {
            bool ready = !busy && session.IsConnected;
            View.Q("lobby").SetEnabled(ready);
            View.Q("composer").SetEnabled(ready && joined != 0);
            View.Q<Button>("previous").SetEnabled(page > 1);
            View.Q<Button>("next").SetEnabled(page < totalPages);
        }

        private async Task LoadPage(int number)
        {
            var result = await Api.ListAsync(number);
            if (disposed) return;
            page = result.Number;
            totalPages = result.PageCount;
            View.Q<Label>("page").text = $"{page} / {totalPages}";
            var rows = View.Q("rooms");
            rows.Clear();
            foreach (var room in result.Rooms)
            {
                var row = new VisualElement();
                row.AddToClassList("room-row");
                var title = new Label(room.Name);
                title.AddToClassList("room-name");
                row.Add(title);
                row.Add(new Label(room.Online + " 人"));
                var join = new Button(() => Run(() => Join(room.Id))) { text = room.Id == joined ? "已加入" : "加入" };
                join.name = "join-" + room.Id;
                join.SetEnabled(room.Id != joined);
                row.Add(join);
                rows.Add(row);
            }
        }

        private async Task CreateRoom()
        {
            var room = await Api.CreateAsync(roomName.value);
            if (disposed) return;
            roomName.value = "";
            await LoadPage(room.Page);
            if (!disposed) Status("已创建 · " + room.Name);
        }

        private async Task Join(int id)
        {
            var room = await Api.JoinAsync(id);
            if (disposed) return;
            joined = room.Id;
            View.Q<Label>("current-room").text = room.Name;
            messages.Clear();
            foreach (var line in history)
                if (line.Room == joined)
                    Append(line.Sender, line.Text);
            Status("已加入 · " + room.Name);
            await LoadPage(page);
        }

        private async Task Send()
        {
            await Api.SendAsync(draft.value);
            if (!disposed)
            {
                draft.value = "";
                Status("已发送");
            }
        }

        private void Receive(int room, string sender, string text)
        {
            history.Enqueue((room, sender, text));
            if (history.Count > 100) history.Dequeue();
            if (room == joined) Append(sender, text);
        }

        private void Append(string sender, string text)
        {
            var label = new Label(sender + "　" + text) { enableRichText = false };
            label.AddToClassList("message");
            messages.Add(label);
            if (messages.contentContainer.childCount > 100) messages.contentContainer.RemoveAt(0);
            label.schedule.Execute(() => messages.ScrollTo(label));
        }

        internal async void Close()
        {
            Detach();
            try
            {
                await session.CloseAsync();
            }
            finally
            {
                session.Dispose();
            }
        }

        public void Dispose()
        {
            Detach();
            session.Dispose();
        }

        private void Detach()
        {
            disposed = true;
            session.MessageReceived -= Receive;
            session.Terminated -= OnSessionClosed;
            TabButton.RemoveFromHierarchy();
            View.RemoveFromHierarchy();
        }
    }
}