// Copyright (C) KitWright. Licensed under MIT.

using KitWright.Editor.Tools.Builtins;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    public sealed class MenuItemGuardTests
    {
        [Test]
        public void MatchBlockingMenuPath_CatchesModalOpenersIncludingTheEllipsisForm()
        {
            Assert.AreEqual("File/Save As", MenuItemFunctions.MatchBlockingMenuPath("File/Save As..."));
            Assert.AreEqual("File/Save As", MenuItemFunctions.MatchBlockingMenuPath("File/Save As…"));
            Assert.AreEqual("File/Exit", MenuItemFunctions.MatchBlockingMenuPath("file/exit"));
            Assert.AreEqual("Assets/Import New Asset", MenuItemFunctions.MatchBlockingMenuPath("Assets/Import New Asset..."));
            Assert.AreEqual("File/Build And Run", MenuItemFunctions.MatchBlockingMenuPath("File/Build And Run"));
        }

        [Test]
        public void LearnedModalPaths_AreRefusedAndClearable()
        {
            var before = MenuItemFunctions.LearnedModalPaths();
            try
            {
                Assert.IsNull(MenuItemFunctions.MatchBlockingMenuPath("Window/Layouts/Default"));

                UnityEditor.EditorPrefs.SetString(MenuItemFunctions.LearnedKey, "Window/Layouts/Default");
                Assert.AreEqual("Window/Layouts/Default",
                    MenuItemFunctions.MatchBlockingMenuPath("Window/Layouts/Default..."));

                MenuItemFunctions.ForgetLearnedModalPaths();
                Assert.IsNull(MenuItemFunctions.MatchBlockingMenuPath("Window/Layouts/Default"));
            }
            finally
            {
                if (before.Length > 0)
                    UnityEditor.EditorPrefs.SetString(MenuItemFunctions.LearnedKey, string.Join("\n", before));
            }
        }

        [Test]
        public void LearnedKey_IsScopedToThisProject()
        {
            StringAssert.StartsWith("KitWright.MenuItem.LearnedModal.", MenuItemFunctions.LearnedKey);
            Assert.Greater(MenuItemFunctions.LearnedKey.Length, "KitWright.MenuItem.LearnedModal.".Length,
                "EditorPrefs is shared across projects, so the key must carry the project pin.");
        }

        [Test]
        public void MatchBlockingMenuPath_LeavesOrdinaryItemsAlone()
        {
            Assert.IsNull(MenuItemFunctions.MatchBlockingMenuPath("GameObject/2D Object/Sprites/Square"));
            Assert.IsNull(MenuItemFunctions.MatchBlockingMenuPath("Edit/Undo"));
            Assert.IsNull(MenuItemFunctions.MatchBlockingMenuPath("Window/Layouts/Default"));
            Assert.IsNull(MenuItemFunctions.MatchBlockingMenuPath("Assets/Refresh"));
            Assert.IsNull(MenuItemFunctions.MatchBlockingMenuPath(null));
            Assert.IsNull(MenuItemFunctions.MatchBlockingMenuPath("   "));
        }

        [Test]
        public void ExecuteMenuItem_ListsOnlyThePathsMatchingTheFilter()
        {
            var all = Newtonsoft.Json.Linq.JObject.FromObject(MenuItemFunctions.ExecuteMenuItem());
            var some = Newtonsoft.Json.Linq.JObject.FromObject(MenuItemFunctions.ExecuteMenuItem(filter: "sprite"));

            var paths = some["data"]["items"].ToObject<string[]>();
            Assert.IsNotEmpty(paths);
            foreach (var path in paths)
                StringAssert.Contains("sprite", path.ToLowerInvariant());
            Assert.Less((int)some["data"]["total"], (int)all["data"]["total"]);
        }

        [Test]
        public void FileSave_IsRefusedOnlyWhileItWouldAskForAFileName()
        {
            var refusal = MenuItemFunctions.Refusal("File/Save", false, _ => true, () => true);
            StringAssert.Contains("save_scene", Newtonsoft.Json.JsonConvert.SerializeObject(refusal));

            Assert.IsNull(MenuItemFunctions.Refusal("File/Save", false, _ => true, () => false));
            Assert.IsNull(MenuItemFunctions.Refusal("File/Save", true, _ => true, () => true));
            Assert.IsNull(MenuItemFunctions.Refusal("File/Save Project", false, _ => true, () => true));
        }

        [TestCase("Assets/Import Package/Custom Package...", false, null)]
        [TestCase("File/Save As...", false, null)]
        [TestCase("File/Save As...", true, "save_scene")]
        [TestCase("File/Save Scene As...", false, null)]
        public void AModalRefusalNamesOnlyAToolThatCanDoTheJob(string menuPath, bool neverSavedScene, string tool)
        {
            var refusal = Newtonsoft.Json.Linq.JObject.FromObject(
                MenuItemFunctions.Refusal(menuPath, false, _ => true, () => neverSavedScene));

            Assert.AreEqual(tool, (string)refusal["data"]["tool_instead"]);
            StringAssert.Contains("allow_modal=true", (string)refusal["hint"]);
        }

        [Test]
        public void ExecuteMenuItem_RefusesAModalOpenerButHonoursTheOptOut()
        {
            var refused = Newtonsoft.Json.JsonConvert.SerializeObject(
                MenuItemFunctions.ExecuteMenuItem("File/Save As..."));

            StringAssert.Contains("MENU_ITEM_OPENS_MODAL", refused);

            var ordinary = Newtonsoft.Json.JsonConvert.SerializeObject(
                MenuItemFunctions.ExecuteMenuItem("Edit/Undo"));
            Assert.IsFalse(ordinary.Contains("MENU_ITEM_OPENS_MODAL"));
        }
    }
}
