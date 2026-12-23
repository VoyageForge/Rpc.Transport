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

namespace VoyageForge.Rpc.Transport.Tests.Samples
{
    public sealed class BidirectionalSceneTests
    {
        [UnitySetUp]
        public IEnumerator Enter() { yield return new EnterPlayMode(); }

        [UnityTearDown]
        public IEnumerator Exit() { if (Application.isPlaying) yield return new ExitPlayMode(); }

        [UnityTest]
        public IEnumerator 面板能在连接中取消并在登录后自动恢复()
        {
            var path = AssetDatabase.FindAssets("BidirectionalRpcDemo t:Scene")
                .Select(AssetDatabase.GUIDToAssetPath)
                .First(p => p.EndsWith("/Scenes/BidirectionalRpcDemo.unity", StringComparison.Ordinal));
            yield return EditorSceneManager.LoadSceneAsyncInPlayMode(path,
                new LoadSceneParameters(LoadSceneMode.Additive));
            yield return null;
            var root = SceneManager.GetSceneByPath(path).GetRootGameObjects()
                .Select(o => o.GetComponent<UIDocument>()).First(d => d != null).rootVisualElement;

            void Click(string name)
            {
                var button = root.Q<Button>(name);
                Assert.IsTrue(button.enabledInHierarchy, name);
                using var submit = NavigationSubmitEvent.GetPooled();
                submit.target = button;
                button.SendEvent(submit);
            }

            IEnumerator WaitFor(string name, string text)
            {
                var label = root.Q<Label>(name);
                float until = Time.realtimeSinceStartup + 8;
                while (!label.text.Contains(text) && Time.realtimeSinceStartup < until) yield return null;
                StringAssert.Contains(text, label.text, root.Q<Label>("log").text);
            }

            Click("connect");
            Click("disconnect");
            Click("connect");
            yield return WaitFor("status", "已连接");
            Click("login");
            yield return WaitFor("notice", "欢迎 demo");
            Assert.AreEqual("demo", root.Q<Label>("identity").text);
            Click("interrupt");
            yield return WaitFor("log", "已恢复原会话");
            Click("profile");
            yield return WaitFor("result", "demo");
            Click("disconnect");
            Assert.AreEqual("未连接", root.Q<Label>("status").text);
            Assert.IsTrue(root.Q<Button>("connect").enabledInHierarchy);
        }
    }
}
