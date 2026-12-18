using MultiplayerCharacter.Framework;
using System.Collections;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(CharacterMetadata))]
public class CharacterSizingEditor : Editor
{
    private const float EYE_LEVEL_HEIGHT = 1.62f;
    private const float MAX_HEAD_HEIGHT = 1.75f;
    private const float RULER_X_OFFSET = 0.55f;

    private static GUIStyle _labelStyle;
    private static GUIStyle LabelStyle
    {
        get
        {
            if (_labelStyle == null)
            {
                _labelStyle = new GUIStyle(GUI.skin.box)
                {
                    fontSize = 11,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleLeft
                };
                _labelStyle.normal.textColor = Color.white;
            }
            return _labelStyle;
        }
    }

    private void OnSceneGUI()
    {
        CharacterMetadata metadata = (CharacterMetadata)target;

        if (metadata == null)
            return;

        //    Transforms all 'Handles' drawing calls from local character coordinates
        //    (0,0,0 = character's root feet) into world space automatically.
        Matrix4x4 previousMatrix = Handles.matrix;
        Handles.matrix = metadata.transform.localToWorldMatrix;

        // Draw floor disc and cross
        Handles.color = Color.cyan;
        Handles.DrawWireDisc(Vector3.zero, Vector3.up, 0.5f);
        Handles.DrawLine(new Vector3(-0.5f, 0f, 0f), new Vector3(0.5f, 0f, 0f));
        Handles.DrawLine(new Vector3(0f, 0f, -0.5f), new Vector3(0f, 0f, 0.5f));

        //Draw vertical rulers
        Handles.color = Color.white;
        Handles.DrawAAPolyLine
        (
            100f,
            new Vector3(RULER_X_OFFSET, 0f, 0f),
            new Vector3(RULER_X_OFFSET, MAX_HEAD_HEIGHT, 0f)
        );

        Handles.color = Color.yellow;
        for (float h = 0f; h <= MAX_HEAD_HEIGHT + 0.001f; h += 0.25f)
        {
            Handles.DrawAAPolyLine(2f,
                new Vector3(RULER_X_OFFSET, h, 0f),
                new Vector3(RULER_X_OFFSET - 0.06f, h, 0f)
            );
            Handles.Label(new Vector3(RULER_X_OFFSET + 0.05f, h, 0f), $"{h:0.00}m", LabelStyle);
        }

        DrawHeightGuide(EYE_LEVEL_HEIGHT, Color.green, "Recommended Eye Level / Pupils (1.62m)");
        DrawHeightGuide(MAX_HEAD_HEIGHT, new Color(0.5f, 0.85f, 1f), "Recommended Head Height (1.75m)");

        // Restore the previous matrix to avoid affecting other scene drawing
        Handles.matrix = previousMatrix;
    }

    private static void DrawHeightGuide(float height, Color color, string labelText)
    {
        Handles.color = color;
        // Draw a 3px horizontal crossbar across the character
        Handles.DrawAAPolyLine(3f,
            new Vector3(-0.45f, height, 0f),
            new Vector3(0.45f, height, 0f)
        );
        // Place the callout badge on the left side (opposite the vertical ruler)
        Handles.Label(new Vector3(-0.48f, height, 0f), labelText, LabelStyle);
    }
}
