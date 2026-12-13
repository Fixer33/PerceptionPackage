using System;
using System.Collections.Generic;
using Fixer33.Perception.Awareness;
using UnityEditor;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>
    /// Inspector of <see cref="PerceptionAwareness"/>: the model is a <c>[SerializeReference]</c> field, which Unity shows only once it has a type, so this
    /// adds a dropdown of every non-abstract <see cref="IAwarenessModel"/> (the shipped ones and the game's own) that swaps it, then the model's own settings.
    /// </summary>
    [CustomEditor(typeof(PerceptionAwareness))]
    internal sealed class PerceptionAwarenessEditor : UnityEditor.Editor
    {
        private static List<Type> _types;

        private static List<Type> Types()
        {
            if (_types != null)
                return _types;
            _types = new List<Type>();
            foreach (Type type in TypeCache.GetTypesDerivedFrom<IAwarenessModel>())
            {
                if (!type.IsAbstract && !type.IsInterface && !typeof(UnityEngine.Object).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) != null)
                    _types.Add(type);
            }

            _types.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            return _types;
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            SerializedProperty model = serializedObject.FindProperty("_model");
            List<Type> types = Types();
            Type current = model.managedReferenceValue?.GetType();

            var names = new string[types.Count + 1];
            names[0] = "(none)";
            int index = 0;
            for (int i = 0; i < types.Count; i++)
            {
                names[i + 1] = ObjectNames.NicifyVariableName(types[i].Name);
                if (types[i] == current)
                    index = i + 1;
            }

            int picked = EditorGUILayout.Popup(new GUIContent("Model", "How stimuli become meters"), index, names);
            if (picked != index)
                model.managedReferenceValue = picked == 0 ? null : Activator.CreateInstance(types[picked - 1]);

            if (model.managedReferenceValue != null)
                EditorGUILayout.PropertyField(model, new GUIContent("Model settings"), true);

            DrawPropertiesExcluding(serializedObject, "m_Script", "_model");
            serializedObject.ApplyModifiedProperties();
        }
    }
}
