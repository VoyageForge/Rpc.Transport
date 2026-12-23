using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace VoyageForge.Rpc.Transport.Samples.ChatRoom.Tests
{
    public sealed class ChatRoomSceneTests
    {
        private static IEnumerator WaitFor(Func<bool> condition, string description)
        {
            float deadline = Time.realtimeSinceStartup + 8;
            while (!condition() && Time.realtimeSinceStartup < deadline) yield return null;
            Assert.IsTrue(condition(), description);
        }

        private static void Click(Button button)
        {
            Assert.IsTrue(button.enabledInHierarchy, button.name);
            using var submit = NavigationSubmitEvent.GetPooled();
            submit.target = button;
            button.SendEvent(submit);
        }

        [UnitySetUp]
        public IEnumerator Enter() { yield return new EnterPlayMode(); }

        [UnityTest]
        public IEnumerator 无界面双客户端完成建房加入和推送()
        {
            var demo = ChatRoomSample.RunAsync();
            yield return WaitFor(() => demo.IsCompleted, "客户端应在同一房间完成推送");
            Assert.AreEqual("小雨说「周六见」", demo.GetAwaiter().GetResult());
        }

        [UnityTest]
        public IEnumerator 三个标签页通过独立连接分页建房并隔离房间消息()
        {

            string path = AssetDatabase.FindAssets("ChatRoom t:Scene").Select(AssetDatabase.GUIDToAssetPath)
                .First(p => p.EndsWith("/Scenes/ChatRoom.unity", StringComparison.Ordinal));
            string startupError = "";
            void Capture(string message, string trace, LogType type)
            {
                if (type == LogType.Exception || type == LogType.Error) startupError += message + "\n" + trace + "\n";
            }
            Application.logMessageReceived += Capture;
            try
            {
                yield return EditorSceneManager.LoadSceneAsyncInPlayMode(path, new LoadSceneParameters(LoadSceneMode.Additive));
                yield return null;
            }
            finally { Application.logMessageReceived -= Capture; }
            var scene = SceneManager.GetSceneByPath(path);
            var ui = scene.GetRootGameObjects().Select(o => o.GetComponent<ChatRoomPanel>()).First(p => p != null);
            var root = ui.GetComponent<UIDocument>().rootVisualElement;
            var pages = root.Q("pages");
            Assert.NotNull(pages, "场景应加载聊天室布局。" + startupError);
            Assert.AreEqual(1, pages.childCount, "启动后应自动打开第一个客户端。" + startupError);
            var first = pages[0];
            yield return WaitFor(() => first.Q<Button>("refresh").enabledInHierarchy && first.Q<Label>("page").text == "1 / 2", "第一页应就绪");
            Assert.AreEqual(4, first.Q<ScrollView>("rooms").contentContainer.childCount);
            Assert.IsFalse(first.Q<Button>("previous").enabledInHierarchy);
            Click(first.Q<Button>("next"));
            yield return WaitFor(() => first.Q<Label>("page").text == "2 / 2", "应加载第二页");
            Assert.AreEqual(2, first.Q<ScrollView>("rooms").contentContainer.childCount);
            Assert.IsFalse(first.Q<Button>("next").enabledInHierarchy);

            first.Q<TextField>("room-name").value = "测试房间";
            Click(first.Q<Button>("create"));
            yield return WaitFor(() => first.Q<Button>("join-7") != null, "创建的房间应出现在最后一页");
            Click(first.Q<Button>("join-7"));
            yield return WaitFor(() => first.Q<Button>("send").enabledInHierarchy, "创建者可加入并聊天");

            Click(root.Q<Button>("add-client"));
            var second = pages[1];
            yield return WaitFor(() => second.Q<Button>("next").enabledInHierarchy && second.Q<Label>("page").text == "1 / 2", "新客户端从第一页开始");
            Click(second.Q<Button>("next"));
            yield return WaitFor(() => second.Q<Button>("join-7") != null, "第二个客户端能获取新房间");
            Click(second.Q<Button>("join-7"));
            yield return WaitFor(() => second.Q<Button>("send").enabledInHierarchy, "第二个客户端已加入");

            Click(root.Q<Button>("add-client"));
            var third = pages[2];
            yield return WaitFor(() => third.Q<Button>("join-1") != null, "第三个客户端就绪");
            Click(third.Q<Button>("join-1"));
            yield return WaitFor(() => third.Q<Button>("send").enabledInHierarchy, "第三个客户端加入不同房间");
            var tabs = root.Q<ScrollView>("tabs");
            Click((Button)tabs.contentContainer[0]);
            first.Q<TextField>("draft").value = "你好，房间";
            Click(first.Q<Button>("send"));
            yield return WaitFor(() => first.Q<Label>("status").text == "已发送", "发送与房间回调均已完成");
            Assert.AreEqual(1, first.Q<ScrollView>("messages").contentContainer.childCount);
            Click((Button)tabs.contentContainer[1]);
            Assert.AreEqual(DisplayStyle.Flex, second.style.display.value);
            StringAssert.Contains("你好，房间", ((Label)second.Q<ScrollView>("messages").contentContainer[0]).text);
            Assert.AreEqual(0, third.Q<ScrollView>("messages").contentContainer.childCount);
            Click(second.Q<Button>("close-client"));
            Assert.AreEqual(2, pages.childCount);
            Assert.AreEqual(2, tabs.contentContainer.childCount);
        }

        [UnityTearDown]
        public IEnumerator Exit() { if (Application.isPlaying) yield return new ExitPlayMode(); }
    }
}
