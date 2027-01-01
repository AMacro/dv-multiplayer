//
//SpingManager.cs for unity-chan!
//
//Original Script is here:
//ricopin / SpingManager.cs
//Rocket Jump : http://rocketjump.skr.jp/unity3d/109/
//https://twitter.com/ricopin416
//
//Revised by N.Kobayashi 2014/06/24
//           Y.Ebata
//
using UnityEngine;
using System.Collections;

namespace MultiplayerCharacter.Physics
{
    [AddComponentMenu("Multiplayer/Physics/Spring Manager", 100)]
    public class SpringManager : MonoBehaviour
    {
        //Kobayashi
        // DynamicRatio is paramater for activated level of dynamic animation 
        public float dynamicRatio = 1.0f;

        public bool CompensateForRootMotion = true;

        //Ebata
        public float stiffnessForce = 0.01f;
        public AnimationCurve stiffnessCurve = AnimationCurve.Linear(0f, 1f, 1f, 1f);
        public float dragForce = 0.4f;
        public AnimationCurve dragCurve = AnimationCurve.Linear(0f, 1f, 1f, 1f);
        public SpringBone[] springBones;

        private Vector3 lastManagerPosition;

        void Start()
        {
            UpdateParameters();

            lastManagerPosition = transform.position;
        }

        void Update()
        {
#if UNITY_EDITOR
        //Kobayashi
        if(dynamicRatio >= 1.0f)
            dynamicRatio = 1.0f;
        else if(dynamicRatio <= 0.0f)
            dynamicRatio = 0.0f;
        //Ebata
        UpdateParameters();
#endif
        }

        private void LateUpdate()
        {
            // calculate the delta of the manager's position since the last frame
            Vector3 rootDelta = transform.position - lastManagerPosition;
            lastManagerPosition = transform.position;

            //Kobayashi
            if (dynamicRatio != 0.0f)
            {
                for (int i = 0; i < springBones.Length; i++)
                {
                    if (dynamicRatio > springBones[i].threshold)
                    {
                        if (CompensateForRootMotion)
                            springBones[i].CompensateForRootMovement(rootDelta);
                        springBones[i].UpdateSpring();
                    }
                }
            }
        }

        private void UpdateParameters()
        {
            UpdateParameter("stiffnessForce", stiffnessForce, stiffnessCurve);
            UpdateParameter("dragForce", dragForce, dragCurve);
        }

        private void UpdateParameter(string fieldName, float baseValue, AnimationCurve curve)
        {
            var start = curve.keys[0].time;
            var end = curve.keys[curve.length - 1].time;
            //var step	= (end - start) / (springBones.Length - 1);

            var prop = springBones[0].GetType().GetField(fieldName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);

            for (int i = 0; i < springBones.Length; i++)
            {
                //Kobayashi
                if (!springBones[i].isUseEachBoneForceSettings)
                {
                    var scale = curve.Evaluate(start + (end - start) * i / (springBones.Length - 1));
                    prop.SetValue(springBones[i], baseValue * scale);
                }
            }
        }

        // Called when the script is added in the editor or reset in the inspector
        private void Reset()
        {
            dynamicRatio = 1.0f;
            stiffnessForce = 0.01f;
            stiffnessCurve = AnimationCurve.Linear(0f, 1f, 1f, 1f);
            dragForce = 0.4f;
            dragCurve = AnimationCurve.Linear(0f, 1f, 1f, 1f);

            // Bonus: Auto-gather all SpringBone components in child hierarchy!
            springBones = GetComponentsInChildren<SpringBone>(true);
        }
    }
}
