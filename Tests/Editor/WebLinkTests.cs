// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using KitWright.Editor.Services;
using KitWright.Editor.WebLink;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class WebLinkTests
    {
        private const string Name = "KitWright Web Link Test";
        private const string Folder = WebLinkPrefab.Root + "/" + Name;
        private const string Guid = "4b1d7c2e9f3a4c5d8e6f7a8b9c0d1e2f";

        private static readonly string PrefabYaml =
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
            "--- !u!1 &100000\nGameObject:\n  m_ObjectHideFlags: 0\n  serializedVersion: 6\n  m_Component:\n" +
            "  - component: {fileID: 100001}\n  - component: {fileID: 100002}\n  m_Layer: 0\n  m_Name: Root\n  m_IsActive: 1\n" +
            "--- !u!4 &100001\nTransform:\n  m_GameObject: {fileID: 100000}\n  m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}\n" +
            "  m_LocalScale: {x: 1, y: 1, z: 1}\n  m_Children: []\n  m_Father: {fileID: 0}\n" +
            "--- !u!212 &100002\nSpriteRenderer:\n  m_GameObject: {fileID: 100000}\n  m_Enabled: 1\n" +
            "  m_Sprite: {fileID: 21300000, guid: " + Guid + ", type: 3}\n";

        private static readonly string PictureMeta =
            "fileFormatVersion: 2\nguid: " + Guid + "\nTextureImporter:\n  serializedVersion: 13\n  spriteMode: 1\n  textureType: 8\n";

        private const string BrowserKey = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        private bool _wasRunning;
        private bool _wasEnabled;
        private string _wasTrusted;
        private bool _hadRoot;

        [SetUp]
        public void SetUp()
        {
            _wasRunning = WebLinkServer.Port != 0;
            _hadRoot = AssetDatabase.IsValidFolder(WebLinkPrefab.Root);
            _wasEnabled = WebLinkServer.Enabled;
            _wasTrusted = EditorPrefs.GetString(WebLinkServer.TrustedPref, string.Empty);
            WebLinkServer.Stop();
            EditorPrefs.SetString(WebLinkServer.TrustedPref, WebLinkServer.HashOf(BrowserKey));
            Assert.IsTrue(WebLinkServer.Start());
        }

        [TearDown]
        public void TearDown()
        {
            StageUtility.GoToMainStage();
            WebLinkServer.Stop();
            AssetDatabase.DeleteAsset(_hadRoot ? Folder : WebLinkPrefab.Root);
            Restore(WebLinkServer.EnabledPref, _wasEnabled, () => EditorPrefs.SetBool(WebLinkServer.EnabledPref, true));
            Restore(WebLinkServer.TrustedPref, _wasTrusted.Length > 0, () => EditorPrefs.SetString(WebLinkServer.TrustedPref, _wasTrusted));
            if (_wasRunning)
                WebLinkServer.Start();
        }

        [UnityTest]
        public IEnumerator State_NamesTheProjectAndWhatItIsDoing()
        {
            var before = DateTime.Now;
            var answer = Send("GET", "/v1/state");
            yield return Until(answer);

            Assert.GreaterOrEqual(WebLinkServer.LastSeen, before);
            StringAssert.StartsWith("Connected to spritelens.com", WebLinkServer.Status);
            StringAssert.StartsWith("HTTP/1.1 200", answer.Result);
            StringAssert.Contains("Access-Control-Allow-Origin: https://spritelens.com\r\n", answer.Result);
            StringAssert.Contains("\"folder\":\"" + Path.GetFileName(ApplicationPaths.ProjectRoot) + "\"", answer.Result);
            StringAssert.Contains("\"playing\":false", answer.Result);
            StringAssert.DoesNotContain(ApplicationPaths.ProjectRoot.Replace('\\', '/'), answer.Result.Replace("\\\\", "/"));
        }

        [UnityTest]
        public IEnumerator ABrowserNotConnected_LearnsNothing([Values(null, "", "another-key-another-key-another-key")] string key)
        {
            var seen = WebLinkServer.LastSeen;
            foreach (var (method, path) in new[] { ("GET", "/v1/state"), ("GET", "/v1/free?name=a"), ("POST", "/v1/prefab") })
            {
                var answer = Send(method, path, method == "POST" ? Body() : null, key: key);
                yield return Until(answer);
                StringAssert.StartsWith("HTTP/1.1 401", answer.Result, path);
                StringAssert.EndsWith("{\"error\":\"pair\",\"message\":\"\"}", answer.Result);
            }

            Assert.IsFalse(Directory.Exists(Folder));
            Assert.AreEqual(seen, WebLinkServer.LastSeen);
        }

        [UnityTest]
        public IEnumerator TheCodeUnityOpenedThePageWith_ConnectsOneBrowserOnce()
        {
            const string first = "first-browser-first-browser-first-browser";
            const string second = "second-browser-second-browser-second";
            var url = new Uri(WebLinkServer.NewConnectUrl());
            Assert.AreEqual("https://spritelens.com/studio", url.GetLeftPart(UriPartial.Query));
            StringAssert.Contains("&product=" + Uri.EscapeDataString(Application.productName) + "&folder=", url.Fragment);
            var code = url.Fragment.Split('&')[1].Substring("unity=".Length);

            foreach (var (sent, key, status) in new[]
                     {
                         (new string('0', code.Length), first, 403), (code, "short", 401), (code + new string('0', 64), first, 413),
                         (code, first, 200), (code, second, 403)
                     })
            {
                var answer = Send("POST", "/v1/pair", sent, key: key);
                yield return Until(answer);
                StringAssert.StartsWith("HTTP/1.1 " + status, answer.Result);
                Assert.AreEqual(status == 200, answer.Result.Contains("\"folder\""));
            }

            WebLinkServer.Stop();
            Assert.IsTrue(WebLinkServer.Start());
            foreach (var (key, status) in new[] { (first, 200), (BrowserKey, 200), (second, 401) })
            {
                var answer = Send("GET", "/v1/state", key: key);
                yield return Until(answer);
                StringAssert.StartsWith("HTTP/1.1 " + status, answer.Result);
            }

            StringAssert.DoesNotContain(first, EditorPrefs.GetString(WebLinkServer.TrustedPref));
        }

        [UnityTest]
        public IEnumerator TurnedOffAndOn_NobodyIsConnected()
        {
            WebLinkServer.SetEnabled(false);
            Assert.AreEqual(0, WebLinkServer.Port);
            Assert.IsFalse(WebLinkServer.Paired);
            WebLinkServer.SetEnabled(true);

            Assert.IsFalse(WebLinkServer.Paired);
            StringAssert.StartsWith("Not connected yet.", WebLinkServer.Status);
            var answer = Send("GET", "/v1/state");
            yield return Until(answer);
            StringAssert.StartsWith("HTTP/1.1 401", answer.Result);
        }

        [UnityTest]
        public IEnumerator AnotherOrigin_IsRefusedWithNoCorsHeader([Values(
            null, "null", "http://spritelens.com", "https://spritelens.com.evil.example", "https://www.spritelens.com",
            "https://spritelens.com:8443", "http://localhost:5173")] string origin)
        {
            var seen = WebLinkServer.LastSeen;
            foreach (var (method, path) in new[] { ("GET", "/v1/state"), ("POST", "/v1/prefab"), ("OPTIONS", "/v1/prefab") })
            {
                var answer = Send(method, path, method == "POST" ? Body() : null, origin: origin);
                yield return Until(answer);

                StringAssert.StartsWith("HTTP/1.1 403", answer.Result);
                StringAssert.DoesNotContain("Access-Control", answer.Result);
            }

            Assert.IsFalse(Directory.Exists(Folder));
            Assert.AreEqual(seen, WebLinkServer.LastSeen);
        }

        [UnityTest]
        public IEnumerator TwoOrigins_AreRefused()
        {
            var answer = Send("GET", "/v1/state", extra: "Origin: https://spritelens.com\r\n");
            yield return Until(answer);
            StringAssert.StartsWith("HTTP/1.1 403", answer.Result);
        }

        [UnityTest]
        public IEnumerator AReboundHost_IsRefused([Values("evil.example", "localhost", "127.0.0.1", "127.0.0.1:1")] string host)
        {
            var answer = Send("GET", "/v1/state", host: host);
            yield return Until(answer);
            StringAssert.StartsWith("HTTP/1.1 403", answer.Result);
        }

        [UnityTest]
        public IEnumerator Preflight_AllowsThePage()
        {
            var answer = Send("OPTIONS", "/v1/prefab");
            yield return Until(answer);
            StringAssert.StartsWith("HTTP/1.1 204", answer.Result);
            StringAssert.Contains("Access-Control-Allow-Headers: Content-Type, Authorization\r\n", answer.Result);
        }

        [UnityTest]
        public IEnumerator OnlyTheFourRoutesAnswer()
        {
            foreach (var (method, path, status) in new[]
                     {
                         ("GET", "/", 404), ("POST", "/mcp", 404), ("GET", "/v1/state/", 404), ("GET", "/v1/prefab", 405),
                         ("POST", "/v1/state", 405), ("DELETE", "/v1/free", 405), ("GET", "/v1/pair", 405)
                     })
            {
                var answer = Send(method, path, method == "POST" ? "{}" : null);
                yield return Until(answer);
                StringAssert.StartsWith("HTTP/1.1 " + status, answer.Result, method + " " + path);
            }
        }

        [UnityTest]
        public IEnumerator ABodyTooLarge_IsRefusedUnread()
        {
            var answer = Send("POST", "/v1/prefab", length: WebLinkServer.MaxBodyBytes + 1L);
            yield return Until(answer);
            StringAssert.StartsWith("HTTP/1.1 413", answer.Result);
        }

        [UnityTest]
        public IEnumerator Prefab_IsImportedWithItsSprite_AndTheNameIsThenTaken()
        {
            var made = Send("POST", "/v1/prefab", Body());
            yield return Until(made);
            StringAssert.StartsWith("HTTP/1.1 200", made.Result);
            StringAssert.Contains("\"missingScripts\":0", made.Result);

            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/" + Name + ".prefab");
            Assert.IsNotNull(prefab.GetComponent<SpriteRenderer>().sprite);

            var free = Send("GET", "/v1/free?name=" + Uri.EscapeDataString(Name));
            yield return Until(free);
            StringAssert.Contains("{\"free\":\"" + Name + " 2\"}", free.Result);

            var again = Send("POST", "/v1/prefab", Body());
            yield return Until(again);
            StringAssert.StartsWith("HTTP/1.1 409", again.Result);
            StringAssert.Contains("\"error\":\"exists\"", again.Result);
        }

        [Test]
        public void Replace_KeepsTheMetaChangedInUnity()
        {
            Import(Body());
            var meta = Folder + "/a.png.meta";
            var importer = (TextureImporter)AssetImporter.GetAtPath(Folder + "/a.png");
            importer.spritePixelsPerUnit = 37;
            importer.SaveAndReimport();
            var changed = File.ReadAllText(meta);

            Import(Body(replace: true));

            Assert.AreEqual(changed, File.ReadAllText(meta));
        }

        [Test]
        public void Replace_IsRefusedWhileThePrefabHasUnsavedChanges()
        {
            Import(Body());
            var stage = PrefabStageUtility.OpenPrefab(Folder + "/" + Name + ".prefab");
            stage.prefabContentsRoot.name = "Changed";
            EditorSceneManager.MarkSceneDirty(stage.scene);
            try
            {
                Assert.AreEqual("unsaved", Refusal(() => Import(Body(replace: true))));
            }
            finally
            {
                stage.ClearDirtiness();
            }
        }

        [Test]
        public void APictureMovedElsewhere_KeepsItsGuidToItself()
        {
            Import(Body());
            var moved = WebLinkPrefab.Root + "/" + Name + " moved";
            Assert.IsEmpty(AssetDatabase.MoveAsset(Folder, moved));
            try
            {
                Assert.AreEqual("moved", Refusal(() => Import(Body())));
                Assert.IsFalse(Directory.Exists(Folder));
            }
            finally
            {
                AssetDatabase.DeleteAsset(moved);
            }
        }

        [Test]
        public void WhileCompiling_NothingIsWritten()
        {
            CompilationService.IsCompilingOverride = true;
            try
            {
                Assert.AreEqual("busy", Refusal(() => Import(Body())));
            }
            finally
            {
                CompilationService.IsCompilingOverride = null;
            }

            Assert.IsFalse(Directory.Exists(Folder));
        }

        [TestCase("")]
        [TestCase("..")]
        [TestCase("../../Editor")]
        [TestCase("a/b")]
        [TestCase(@"a\b")]
        [TestCase("C:")]
        [TestCase("a.prefab:stream")]
        [TestCase("CON")]
        [TestCase("nul.png")]
        [TestCase(".hidden")]
        [TestCase("dot.")]
        [TestCase("space ")]
        [TestCase("ignored~")]
        [TestCase("line\nbreak")]
        public void UnsafeNames_AreRefused(string name)
        {
            Assert.IsFalse(WebLinkPrefab.IsSafeName(name));
            Assert.AreEqual("name", Refusal(() => WebLinkPrefab.Parse(Encoding.UTF8.GetBytes(Body(name: name)))));
        }

        [TestCase("Run.cs", "class A {}")]
        [TestCase("Run.asmdef", "{}")]
        [TestCase("Other.prefab", "%YAML 1.1")]
        [TestCase("b.png", "not a picture")]
        [TestCase("b.png.meta", "fileFormatVersion: 2\nguid: 4b1d7c2e9f3a4c5d8e6f7a8b9c0d1e2f\nTextureImporter:\n")]
        [TestCase("../a.png", "x")]
        public void AnyOtherFile_IsRefused(string file, string text)
        {
            Assert.AreEqual("file", Refusal(() => WebLinkPrefab.Parse(Encoding.UTF8.GetBytes(Body(extra: (file, text))))));
        }

        [TestCase("fileFormatVersion: 2\nguid: 4b1d7c2e9f3a4c5d8e6f7a8b9c0d1e2f\nScriptedImporter:\n")]
        [TestCase("fileFormatVersion: 2\nguid: 4b1d7c2e9f3a4c5d8e6f7a8b9c0d1e2f\nTextureImporter:\n  a: 1\nScriptedImporter:\n")]
        [TestCase("fileFormatVersion: 2\nguid: 4b1d7c2e9f3a4c5d8e6f7a8b9c0d1e2f\nTextureImporter:\n  a: 1\rScriptedImporter:\n")]
        [TestCase("fileFormatVersion: 2\nguid: 4b1d7c2e9f3a4c5d8e6f7a8b9c0d1e2f\nTextureImporter:\n  a: 1\u2028ScriptedImporter:\n")]
        [TestCase("fileFormatVersion: 2\nTextureImporter:\n")]
        public void AMetaForAnotherImporter_IsRefused(string meta)
        {
            Assert.AreEqual("file", Refusal(() => WebLinkPrefab.Parse(Encoding.UTF8.GetBytes(Body(meta: meta)))));
        }

        [TestCase("")]
        [TestCase("[]")]
        [TestCase("{\"name\":")]
        public void ABrokenBody_IsRefused(string body)
        {
            Assert.AreEqual("json", Refusal(() => WebLinkPrefab.Parse(Encoding.UTF8.GetBytes(body))));
        }

        [Test]
        public void Stop_ClosesThePort_AndStartTakesItAgain()
        {
            var port = WebLinkServer.Port;
            WebLinkServer.Stop();
            using (var client = new TcpClient())
                Assert.Throws<SocketException>(() => client.Connect(IPAddress.Loopback, port));

            Assert.IsTrue(WebLinkServer.Start());
            Assert.AreEqual(port, WebLinkServer.Port);
        }

        [Test]
        public void ATakenPort_IsLeftToItsOwner()
        {
            var port = WebLinkServer.Port;
            WebLinkServer.Stop();
            var other = new TcpListener(IPAddress.Loopback, port);
            other.Start();
            try
            {
                Assert.IsTrue(WebLinkServer.Start());
                Assert.AreNotEqual(port, WebLinkServer.Port);
            }
            finally
            {
                other.Stop();
            }
        }

        private static void Import(string body) => WebLinkPrefab.Parse(Encoding.UTF8.GetBytes(body)).Import();

        private static string Refusal(TestDelegate act) => Assert.Throws<WebLinkException>(act).Code;

        private static string Body(bool replace = false, string name = Name, string meta = null, (string name, string text)? extra = null)
        {
            var picture = new Texture2D(2, 2);
            var png = picture.EncodeToPNG();
            UnityEngine.Object.DestroyImmediate(picture);

            var files = new[]
                {
                    ("a.png", png),
                    ("a.png.meta", Encoding.UTF8.GetBytes(meta ?? PictureMeta)),
                    (name + ".prefab", Encoding.UTF8.GetBytes(PrefabYaml))
                }
                .Concat(extra.HasValue
                    ? new[] { (extra.Value.name, Encoding.UTF8.GetBytes(extra.Value.text)) }
                    : Array.Empty<(string, byte[])>())
                .Select(file => new { name = file.Item1, base64 = Convert.ToBase64String(file.Item2) })
                .ToArray();
            return MCP.Server.JsonCodec.Serialize(new { name, replace, files });
        }

        private static void Restore(string pref, bool had, Action set)
        {
            if (had)
                set();
            else
                EditorPrefs.DeleteKey(pref);
        }

        // The test holds the editor thread, so it must yield while the server waits for that thread.
        private static IEnumerator Until(Task task)
        {
            for (var frames = 0; !task.IsCompleted && frames < 5000; frames++)
                yield return null;
            Assert.IsTrue(task.IsCompleted, "The server did not answer.");
        }

        private static Task<string> Send(string method, string path, string body = null, string origin = WebLinkServer.AllowedOrigin,
            string host = null, string extra = "", long length = -1, string key = BrowserKey)
        {
            var port = WebLinkServer.Port;
            return Task.Run(() =>
            {
                using (var client = new TcpClient())
                {
                    client.Connect(IPAddress.Loopback, port);
                    var bytes = Encoding.UTF8.GetBytes(body ?? string.Empty);
                    var head = $"{method} {path} HTTP/1.1\r\nHost: {host ?? "127.0.0.1:" + port}\r\n" +
                               (origin == null ? string.Empty : $"Origin: {origin}\r\n") +
                               (key == null ? string.Empty : $"Authorization: Bearer {key}\r\n") + extra +
                               $"Content-Length: {(length < 0 ? bytes.Length : length)}\r\n\r\n";
                    var stream = client.GetStream();
                    var request = Encoding.ASCII.GetBytes(head).Concat(bytes).ToArray();
                    stream.Write(request, 0, request.Length);
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                        return reader.ReadToEnd();
                }
            });
        }
    }
}
