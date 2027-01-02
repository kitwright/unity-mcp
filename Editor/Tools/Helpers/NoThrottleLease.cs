// Copyright (C) KitWright. Licensed under MIT.
using UnityEditor;

namespace KitWright.Editor.Tools.Helpers
{
    [InitializeOnLoad]
    internal static class NoThrottleLease
    {
        internal const string InteractionModeKey = "InteractionMode";
        internal const string ApplicationIdleTimeKey = "ApplicationIdleTime";
        internal const string ActiveKey = "KitWright.NoThrottle.Active";
        internal const string PrevInteractionModeKey = "KitWright.NoThrottle.PrevInteractionMode";
        internal const string PrevIdleTimeKey = "KitWright.NoThrottle.PrevIdleTime";

        static NoThrottleLease()
        {
            RestoreLeftoverLease();
        }

        internal static void RestoreLeftoverLease()
        {
            if (!EditorPrefs.GetBool(ActiveKey, false))
                return;

            EditorPrefs.SetInt(InteractionModeKey, EditorPrefs.GetInt(PrevInteractionModeKey, 0));
            EditorPrefs.SetInt(ApplicationIdleTimeKey, EditorPrefs.GetInt(PrevIdleTimeKey, 4));
            EditorPrefs.DeleteKey(ActiveKey);
            EditorPrefs.DeleteKey(PrevInteractionModeKey);
            EditorPrefs.DeleteKey(PrevIdleTimeKey);
        }
    }
}
