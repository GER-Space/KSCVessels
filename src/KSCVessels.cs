using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace KSCVessels
{
    public class KSCVessels : VesselModule
    {

        int rootIdx => vessel.protoVessel.rootIndex;
        ProtoVessel protoVessel => vessel.protoVessel;
        Part rootPart;

        private static List<string> blackList = new List<string>();
        private static List<string> delayList = new List<string>();
        private static bool isInitialized = false;

        // Modules that fail at runtime are added to the blacklist and saved next to the shipped KSCVessels.cfg.
        // The file uses the same KSCVessel_ModuleBlackList node, so the GameDatabase merges it with the shipped
        // list on the next start. It is not part of the release zip, so updates don't overwrite it.
        private const string blackListNodeName = "KSCVessel_ModuleBlackList";
        private static List<string> autoBlackList = new List<string>();
        private static string AutoBlackListPath => Path.Combine(Path.Combine(Path.Combine(KSPUtil.ApplicationRootPath, "GameData"), "KSCVessels"), "KSCVessels_AutoBlackList.cfg");

        static SpaceCenterCamera2 spaceCenterCam;

        List<Part> allObjects = new List<Part>();
        private bool partsLoaded = false;

        // load when the camera comes closer than loadRange, unload beyond unloadRange (hysteresis)
        private const float loadRange = 8000f;
        private const float unloadRange = 9000f;
        private const float checkInterval = 1f;

        new public void Start()
        {
            // only work in the spaceCenter Scene
            if (HighLogic.LoadedScene != GameScenes.SPACECENTER)
            { 
                return;
            }
            if (vessel.protoVessel == null)
            {
                return;
            }

            // ignore asteroids and other spaceObjects
            if (vessel.vesselType == VesselType.SpaceObject || vessel.vesselType == VesselType.Unknown)
            {
                return;
            }

            if (!isInitialized)
            {
                Initialize();
            }

            StartCoroutine(WatchCameraDistance());
        }


        /// <summary>
        /// Loads the vessel's parts when the Space Center camera is near it, and removes them again
        /// when the camera moves away. The check runs repeatedly instead of once in Start(), because
        /// other mods (e.g. Kerbal Konstructs) move the camera to the active launch site after the
        /// VesselModules have started, and can move it again while the scene is open.
        /// </summary>
        private IEnumerator WatchCameraDistance()
        {
            // give the scene (and other mods) time to place the camera
            yield return null;
            yield return new WaitForSecondsRealtime(0.5f);

            WaitForSecondsRealtime wait = new WaitForSecondsRealtime(checkInterval);

            while (HighLogic.LoadedScene == GameScenes.SPACECENTER && vessel != null)
            {
                SpaceCenterCamera2 cam = GetSpaceCenterCam();
                if (cam != null)
                {
                    float distance = Vector3.Distance(vessel.transform.position, cam.transform.position);

                    if (!partsLoaded && distance < loadRange)
                    {
                        LoadVessel();
                    }
                    else if (partsLoaded && distance > unloadRange)
                    {
                        UnloadVessel();
                    }
                }
                yield return wait;
            }
        }


        private static SpaceCenterCamera2 GetSpaceCenterCam()
        {
            // re-fetch after a scene change (the old camera is destroyed) and prefer the active instance
            if (spaceCenterCam == null || !spaceCenterCam.gameObject.activeInHierarchy)
            {
                SpaceCenterCamera2[] cams = Resources.FindObjectsOfTypeAll<SpaceCenterCamera2>();
                spaceCenterCam = cams.FirstOrDefault(c => c.gameObject.activeInHierarchy) ?? cams.FirstOrDefault();
            }
            return spaceCenterCam;
        }


        private void LoadVessel()
        {
            partsLoaded = true;
            allObjects.Clear();
            rootPart = null;

            try
            {
                rootPart = LoadPart(protoVessel.protoPartSnapshots[rootIdx]);
            }
            catch (Exception e)
            {
                Log.UserWarning("Failed to load root part on " + vessel.vesselName + ": " + e);
            }

            for (int i = 0; i < protoVessel.protoPartSnapshots.Count; i++)
            {
                if (i == rootIdx)
                {
                    continue;
                }
                try
                {
                    LoadPart(protoVessel.protoPartSnapshots[i]);
                }
                catch (Exception e)
                {
                    Log.UserWarning("Failed to load part " + protoVessel.protoPartSnapshots[i].partName + " on " + vessel.vesselName + ": " + e);
                }
            }
        }


        private void UnloadVessel()
        {
            foreach (Part obj in allObjects)
            {
                if (obj != null)
                {
                    if (vessel != null)
                    {
                        vessel.parts.Remove(obj);
                    }
                    obj.gameObject.DestroyGameObject();
                }
            }
            allObjects.Clear();
            rootPart = null;
            partsLoaded = false;
        }


        internal void LoadRootPart()
        {
            ProtoPartSnapshot rootProtoPart = protoVessel.protoPartSnapshots[rootIdx];
            rootPart = (Part)GameObject.Instantiate(rootProtoPart.partPrefab, vessel.transform.position, vessel.transform.rotation);
            rootPart.gameObject.SetActive(true);
            allObjects.Add(rootPart);
        }

        internal Part LoadPart(ProtoPartSnapshot protoPart)
        {
            Part newPart = null;
            try
            {
                newPart = (Part)GameObject.Instantiate(protoPart.partPrefab, vessel.transform.position, vessel.transform.rotation);
            }
            catch (Exception e)
            {
                Log.UserWarning("Could not instantiate part " + protoPart.partName + " on " + vessel.vesselName + ": " + e);
                return null;
            }

            if (rootPart != null)
            {
                newPart.transform.parent = rootPart.transform;
                newPart.setParent(rootPart);
            }
            else
            {
                newPart.transform.parent = vessel.transform;
            }

            newPart.transform.localPosition = protoPart.position;
            newPart.transform.localRotation = protoPart.rotation;
            SetupCrew(newPart, protoPart);
            newPart.gameObject.SetActive(true);

            newPart.vessel = vessel;

            // register the part right away, so it is cleaned up even if a module below misbehaves
            vessel.parts.Add(newPart);
            allObjects.Add(newPart);

            int index = 0;
            foreach (var module in protoPart.modules)
            {
                try
                {
                    module.Load(newPart, ref index);
                }
                catch (Exception e)
                {
                    Log.UserWarning("Module " + module.moduleName + " on " + protoPart.partName + " threw in Load: " + e.Message);
                }
            }

            PartModule[] partModules = newPart.Modules.Cast<PartModule>().ToArray();

            // Pass 1: start every module while the module list is still complete.
            // Some modules (wheel submodules, switchers, ...) look up sibling modules by index,
            // so nothing may be removed before all of them ran.
            // A module that throws must not abort the rest of the part or of the vessel.
            foreach (var module in partModules)
            {
                if (module == null || delayList.Contains(module.moduleName) || blackList.Contains(module.moduleName))
                {
                    continue;
                }
                try
                {
                    Log.Normal("Loaded Module: " + module.moduleName);
                    module.OnAwake();
                    module.OnStart(PartModule.StartState.PreLaunch);
                }
                catch (Exception e)
                {
                    AddToAutoBlackList(module.moduleName, protoPart.partName, e);
                }
            }

            // Pass 2: strip the modules (delayed ones after a few frames), so the part's own
            // Start() and later updates don't run them again.
            foreach (var module in partModules)
            {
                if (module == null)
                {
                    continue;
                }
                try
                {
                    if (delayList.Contains(module.moduleName))
                    {
                        StartCoroutine(CallbackUtil.DelayedCallback(10, DestroyDelayed, module));
                    }
                    else
                    {
                        newPart.Modules.Remove(module);
                        GameObject.DestroyImmediate(module);
                    }
                }
                catch (Exception e)
                {
                    Log.UserWarning("Could not remove module " + module.moduleName + " on " + protoPart.partName + ": " + e.Message);
                }
            }

            return newPart;
        }


        /// <summary>
        /// Gives an EVA kerbal's part its saved crew before it becomes active. An EVA kerbal's expression system (a component on
        /// the kerbal model, not a part module, so it isn't stripped) takes its kerbal from the part's crew in Start;
        /// without it, it uses the prefab's kerbal, which has no experience trait, and throws every frame
        /// (ProtoCrewMember.GetEffect in kerbalExpressionSystem.EVAUpdate). Kerbals whose trait isn't set up get it
        /// set up; an expression system without a kerbal is switched off.
        /// </summary>
        private static void SetupCrew(Part newPart, ProtoPartSnapshot protoPart)
        {
            // only EVA kerbals: crewed pods and cabins keep their empty crew in the Space Center
            kerbalExpressionSystem[] expressionSystems = newPart.GetComponentsInChildren<kerbalExpressionSystem>(true);
            if (expressionSystems.Length == 0)
            {
                return;
            }
            newPart.protoModuleCrew.Clear();
            foreach (ProtoCrewMember kerbal in protoPart.protoModuleCrew)
            {
                if (kerbal == null)
                {
                    continue;
                }
                if (kerbal.experienceTrait == null)
                {
                    KerbalRoster.SetExperienceTrait(kerbal);
                }
                newPart.protoModuleCrew.Add(kerbal);
            }
            ProtoCrewMember first = newPart.protoModuleCrew.FirstOrDefault(k => k.experienceTrait != null);
            foreach (kerbalExpressionSystem expressions in expressionSystems)
            {
                if (first == null)
                {
                    expressions.enabled = false;
                    continue;
                }
                expressions.protoCrewMember = first;
            }
        }


        internal void DestroyDelayed(PartModule module)
        {
            // the part may already be gone (vessel unloaded or recovered)
            if (module == null || module.part == null)
            {
                return;
            }
            module.part.Modules.Remove(module);
            GameObject.DestroyImmediate(module);
        }


        /// <summary>
        /// remove parts when a vessel is recovered
        /// </summary>
        public void OnDestroy()
        {
            UnloadVessel();
        }


        private static void Initialize()
        {
            isInitialized = true;
            //Log.Normal("init called");
            foreach (ConfigNode node in GameDatabase.Instance.GetConfigNodes(blackListNodeName))
            {
                //Log.Normal("cfg Node found");
                foreach (string name in node.GetValues("Entry"))
                {
                    //Log.Normal("added to blacklist: " + name);
                    blackList.Add(name);
                }
            }

            foreach (ConfigNode node in GameDatabase.Instance.GetConfigNodes("KSCVessel_DelayedModules"))
            {
                //Log.Normal("delay cfg Node found");
                foreach (string name in node.GetValues("Entry"))
                {
                    //Log.Normal("added to delayList: " + name);
                    delayList.Add(name);
                }
            }

            LoadAutoBlackList();
        }


        /// <summary>
        /// Reads the modules that were blacklisted automatically in earlier sessions, so they are kept when the
        /// file is rewritten. (The GameDatabase already loaded them into the blacklist.)
        /// Delete an entry or the file to give a module another try.
        /// </summary>
        private static void LoadAutoBlackList()
        {
            try
            {
                if (!File.Exists(AutoBlackListPath))
                {
                    return;
                }
                ConfigNode root = ConfigNode.Load(AutoBlackListPath);
                if (root == null)
                {
                    return;
                }
                foreach (ConfigNode node in root.GetNodes(blackListNodeName))
                {
                    foreach (string name in node.GetValues("Entry"))
                    {
                        if (!autoBlackList.Contains(name))
                        {
                            autoBlackList.Add(name);
                        }
                        if (!blackList.Contains(name))
                        {
                            blackList.Add(name);
                        }
                    }
                }
                if (autoBlackList.Count > 0)
                {
                    Log.UserInfo("Loaded " + autoBlackList.Count + " automatically blacklisted module(s) from " + AutoBlackListPath + ": " + string.Join(", ", autoBlackList.ToArray()));
                }
            }
            catch (Exception e)
            {
                Log.UserWarning("Could not read " + AutoBlackListPath + ": " + e.Message);
            }
        }


        /// <summary>
        /// Blacklists a module that threw, so later parts and vessels (and later sessions) skip it.
        /// </summary>
        private static void AddToAutoBlackList(string moduleName, string partName, Exception e)
        {
            if (string.IsNullOrEmpty(moduleName) || blackList.Contains(moduleName))
            {
                Log.UserWarning("Module " + moduleName + " on " + partName + " threw in OnStart: " + e.Message);
                return;
            }

            blackList.Add(moduleName);
            autoBlackList.Add(moduleName);
            Log.UserWarning("Module " + moduleName + " on " + partName + " threw in OnStart and was added to the blacklist: " + e.Message);
            SaveAutoBlackList();
        }


        private static void SaveAutoBlackList()
        {
            try
            {
                ConfigNode root = new ConfigNode();
                ConfigNode node = root.AddNode(blackListNodeName);
                foreach (string name in autoBlackList)
                {
                    node.AddValue("Entry", name);
                }
                // Save() overwrites the file and writes the header as a "// " comment line
                root.Save(AutoBlackListPath, "Written by KSCVessels: modules that failed in the Space Center scene. Remove an entry (or this file) to retry a module.");
            }
            catch (Exception e)
            {
                Log.UserWarning("Could not write " + AutoBlackListPath + ": " + e.Message);
            }
        }


    }
}
