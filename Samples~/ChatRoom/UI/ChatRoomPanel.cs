using System.Collections.Generic;
using System.Net;
using UnityEngine;
using UnityEngine.UIElements;
using VoyageForge.Rpc.Transport.Tcp;
using VoyageForge.Rpc.Transport.Unity;

namespace VoyageForge.Rpc.Transport.Samples.ChatRoom
{
    /// <summary>一个监听器服务所有标签页。标签只切换视图，隐藏的客户端继续接收消息。</summary>
    [RequireComponent(typeof(UIDocument))]
    public sealed class ChatRoomPanel : MonoBehaviour
    {
        [SerializeField] private VisualTreeAsset clientLayout;
        private readonly List<ChatTab> tabs = new List<ChatTab>();
        private VisualElement root;
        private Button addClient;
        private TcpServer server;
        private IPEndPoint endpoint;
        private int sequence;

        private void OnEnable()
        {
            root = GetComponent<UIDocument>().rootVisualElement;
            
            server = TcpRpcServerHost.Instance.CreateServer();
            var directory = new RoomDirectory(server.Sessions);
            server.RegisterSession(ChatClientSession.Kind, () => new ChatServerSession { Directory = directory });
            endpoint = server.Start(new IPEndPoint(IPAddress.Loopback, 0));
           
            root.Q<Label>("endpoint").text = endpoint.ToString();
            addClient = root.Q<Button>("add-client");
            addClient.clicked += AddClient;
            AddClient();
        }

        private void AddClient()
        {
            var tab = new ChatTab("访客 " + ++sequence, clientLayout.Instantiate(), Select, Remove);
            tabs.Add(tab);
            root.Q<ScrollView>("tabs").Add(tab.TabButton);
            root.Q("pages").Add(tab.View);
            Select(tab);
            tab.Connect(endpoint);
        }

        private void Select(ChatTab selected)
        {
            foreach (var tab in tabs) tab.SetSelected(tab == selected);
            root.Q<ScrollView>("tabs").ScrollTo(selected.TabButton);
        }

        private void Remove(ChatTab tab)
        {
            int index = tabs.IndexOf(tab);
            if (index < 0) return;
            tabs.RemoveAt(index);
            tab.Close();
            if (tabs.Count > 0) Select(tabs[Mathf.Min(index, tabs.Count - 1)]);
        }

        private void OnDisable()
        {
            if (addClient != null) addClient.clicked -= AddClient;
            foreach (var tab in tabs) tab.Dispose();
            tabs.Clear();
            server?.Dispose();
            server = null;
        }
    }
}