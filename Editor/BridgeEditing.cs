using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// The bookkeeping that goes with an edit -- recording undo, marking a scene or object dirty --
    /// only means something while editing. In Play mode most of it refuses outright with "This
    /// cannot be used during play mode", which threw out of every mutating command and made the
    /// bridge unable to touch a running game: one of the things it exists for.
    ///
    /// Play mode changes are discarded when Play mode ends, so there is nothing to record and
    /// nothing to save. These helpers do the bookkeeping while editing and skip it while playing,
    /// leaving the actual change to go through either way.
    /// </summary>
    internal static class BridgeEditing
    {
        /// <summary>
        /// isPlayingOrWillChangePlaymode rather than isPlaying: these APIs refuse from the moment the
        /// Editor commits to entering Play mode, which is before isPlaying has flipped.
        /// </summary>
        public static bool Playing => EditorApplication.isPlayingOrWillChangePlaymode;

        public static void Destroy(Object target)
        {
            if (target == null) return;

            if (Playing) Object.DestroyImmediate(target);
            else Undo.DestroyObjectImmediate(target);
        }

        public static void RegisterCreated(Object created, string undoName)
        {
            if (!Playing && created != null) Undo.RegisterCreatedObjectUndo(created, undoName);
        }

        public static void SetTransformParent(Transform child, Transform parent, string undoName)
        {
            if (child == null) return;

            if (Playing) child.SetParent(parent, true);
            else Undo.SetTransformParent(child, parent, undoName);
        }

        public static Component AddComponent(GameObject gameObject, Type type)
        {
            return Playing ? gameObject.AddComponent(type) : Undo.AddComponent(gameObject, type);
        }

        public static void RecordObject(Object target, string undoName)
        {
            if (!Playing && target != null) Undo.RecordObject(target, undoName);
        }

        public static void MarkSceneDirty(Scene scene)
        {
            if (!Playing && scene.IsValid()) EditorSceneManager.MarkSceneDirty(scene);
        }

        public static void SetDirty(Object target)
        {
            if (!Playing && target != null) EditorUtility.SetDirty(target);
        }
    }
}
