using Expansions.Serenity.DeployedScience.Runtime;
using Experience.Effects;
using KSPCommunityFixes;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine.Profiling;

namespace RealAntennas
{
    public class RACommNetVessel : CommNet.CommNetVessel
    {
        protected const string ModTag = "[RealAntennasCommNetVessel]";
        public readonly List<RealAntenna> antennaList = new List<RealAntenna>();
        public readonly List<RealAntenna> inactiveAntennas = new List<RealAntenna>();
        readonly List<CommNet.ModuleProbeControlPoint> probeControlPoints = new List<CommNet.ModuleProbeControlPoint>();
        readonly List<ModuleDeployableAntenna> deployModules = new List<ModuleDeployableAntenna>();
        EventData<float, float>.OnEvent onDeployMovingHandler;
        EventData<float>.OnEvent onDeployStopHandler;
        private PartResourceDefinition electricChargeDef;

        [KSPField(isPersistant = true)] public bool powered = true;

        public override IScienceDataTransmitter GetBestTransmitter() =>
            (IsConnected && Comm is RACommNode node && node.AntennaTowardsHome() is RealAntenna toHome) ? toHome.Parent : null;

        public override void OnNetworkPreUpdate()
        {
            base.OnNetworkPreUpdate();
            var cluster = GetDeployedScienceCluster(Vessel);
            if (cluster != null)
                powered = cluster.IsPowered;
            else if (Vessel.loaded && electricChargeDef != null)
            {
                Vessel.GetConnectedResourceTotals(electricChargeDef.id, out double amt, out double _);
                powered = amt > 0;
            }
        }

        public double IdlePowerDraw()
        {
            double ec = 0;
            if (!IsDeployedScienceCluster(Vessel))
            {
                foreach (RealAntenna ra in antennaList)
                {
                    ec += ra.IdlePowerDraw;
                }
                foreach (RealAntenna ra in inactiveAntennas)
                {
                    ec += ra.IdlePowerDraw;
                }
            }
            return ec;
        }

        protected override void OnStart()
        {
            if (vessel.vesselType == VesselType.Flag || vessel.vesselType <= VesselType.Unknown)
            {
                vessel.vesselModules.Remove(this);
                vessel.connection = null;
                Destroy(this);
            }
            else
            {
                comm = new RACommNode(transform)
                {
                    OnNetworkPreUpdate = new Action(OnNetworkPreUpdate),
                    OnNetworkPostUpdate = new Action(OnNetworkPostUpdate),
                    OnLinkCreateSignalModifier = new Func<CommNet.CommNode, double>(GetSignalStrengthModifier),
                    ParentVessel = Vessel,
                };
                (comm as RACommNode).RAAntennaList = DiscoverAntennas();
                DiscoverProbeControlPoints();
                vessel.connection = this;
                networkInitialised = false;
                if (CommNet.CommNetNetwork.Initialized)
                    OnNetworkInitialized();
                GameEvents.CommNet.OnNetworkInitialized.Add(OnNetworkInitialized);
                GameEvents.onVesselWasModified.Add(OnVesselWasModified);
                if (HighLogic.LoadedScene == GameScenes.TRACKSTATION)
                    GameEvents.onPlanetariumTargetChanged.Add(OnMapFocusChange);

                overridePostUpdate = true;
                electricChargeDef = PartResourceLibrary.Instance.GetDefinition("ElectricCharge");
            }
        }

        // Same as stock, except the search for a remote control source when there is no path home.
        // That search can cover the whole network, and only a loaded vessel or the vessel focused in the
        // tracking station needs it.
        protected override bool CreateControlConnection()
        {
            bool wasConnected = IsConnected;
            bool wasConnectedHome = IsConnectedHome;
            if (!comm.Net.FindHome(comm, controlPath) && (vessel.loaded || doUnloadedUpdate))
                comm.Net.FindClosestControlSource(comm, controlPath);
            IsConnected = controlPath.signal != CommNet.SignalStrength.None;
            IsConnectedHome = IsConnected && controlPath.Last.hopType == CommNet.HopType.Home;
            bool connectedChanged = wasConnected != IsConnected;
            if (connectedChanged)
                GameEvents.CommNet.OnCommStatusChange.Fire(vessel, IsConnected);
            if (wasConnectedHome != IsConnectedHome)
                GameEvents.CommNet.OnCommHomeStatusChange.Fire(vessel, IsConnectedHome);
            return connectedChanged;
        }

        protected override void Update()
        {
            if (vessel.loaded)
            {
                if (vessel.Parts.Count != partCountCache)
                    DiscoverPartModules();
                UpdateControlState();
            }
        }

        public override void OnLoadVessel()
        {
            base.OnLoadVessel();
            // Parts and their modules are recreated on load but the part count is usually unchanged.
            // Force Update to rediscover antennas and resubscribe to deploy events.
            partCountCache = -1;
        }

        protected override void OnDestroy()
        {
            UnsubscribeFromDeployEvents();
            GameEvents.CommNet.OnNetworkInitialized.Remove(OnNetworkInitialized);
            GameEvents.onVesselWasModified.Remove(OnVesselWasModified);
            GameEvents.onPlanetariumTargetChanged.Remove(OnMapFocusChange);
            ReleaseUnloadedAntennaTargets();
            base.OnDestroy();
            comm?.Net.Remove(comm);
            comm = null;
            if (vessel) vessel.connection = null;
        }

        protected override void UpdateComm()
        {
            if (comm is RACommNode raComm)
            {
                raComm.name = gameObject.name;
                raComm.displayName = vessel.GetDisplayName();
                raComm.isControlSource = false;
                raComm.isControlSourceMultiHop = false;
                raComm.antennaRelay.power = raComm.antennaTransmit.power = 0.0;
                hasScienceAntenna = raComm.RAAntennaList.Count > 0;
                DetermineControl();
            }
        }

        private void OnDeployMoving(float from, float to) => DiscoverAntennas();
        private void OnDeployStop(float at) => DiscoverAntennas();

        // Deploy events fire once when the animation starts and once when it stops.
        // Called whenever the part count changes so that docked, decoupled and newly loaded parts are tracked.
        private void SubscribeToDeployEvents()
        {
            UnsubscribeFromDeployEvents();
            if (onDeployMovingHandler == null)
            {
                onDeployMovingHandler = OnDeployMoving;
                onDeployStopHandler = OnDeployStop;
            }

            foreach (Part p in vessel.parts)
            {
                List<PartModule> modules = p.FindModulesImplementingReadOnly<ModuleDeployableAntenna>();
                foreach (ModuleDeployableAntenna mda in modules)
                {
                    mda.OnMoving.Add(onDeployMovingHandler);
                    mda.OnStop.Add(onDeployStopHandler);
                    deployModules.Add(mda);
                }
            }
        }

        private void UnsubscribeFromDeployEvents()
        {
            foreach (ModuleDeployableAntenna mda in deployModules)
            {
                if (mda != null)
                {
                    mda.OnMoving.Remove(onDeployMovingHandler);
                    mda.OnStop.Remove(onDeployStopHandler);
                }
            }
            deployModules.Clear();
        }

        // Fired right after decoupling, undocking and docking, with the parts already moved between vessels.
        // Waiting for Update is too late: the network rebuild for the new vessel runs first and
        // would see the moved antennas on both vessels.
        private void OnVesselWasModified(Vessel v)
        {
            if (v == vessel && vessel.loaded)
                DiscoverPartModules();
        }

        private void DiscoverPartModules()
        {
            partCountCache = vessel.Parts.Count;
            Profiler.BeginSample("RA DiscoverPartModules");
            FindCommandSources();
            if (Comm is RACommNode)
            {
                DiscoverAntennas();
            }
            SubscribeToDeployEvents();
            DiscoverProbeControlPoints();
            Profiler.EndSample();
        }

        private void DiscoverProbeControlPoints()
        {
            probeControlPoints.Clear();

            if (vessel.loaded)
            {
                foreach (Part part in vessel.Parts)
                {
                    if (part.FindModuleImplementingFast<CommNet.ModuleProbeControlPoint>() is CommNet.ModuleProbeControlPoint pcp &&
                        pcp.CanControl())
                    {
                        probeControlPoints.Add(pcp);
                    }
                }
            }
            else
            {
                int index = 0;
                foreach (ProtoPartSnapshot protoPartSnapshot in vessel.protoVessel.protoPartSnapshots)
                {
                    index++;
                    Part part = protoPartSnapshot.partInfo.partPrefab;
                    if (part.FindModuleImplementingFast<CommNet.ModuleProbeControlPoint>() is CommNet.ModuleProbeControlPoint pcp &&
                        pcp.CanControlUnloaded(protoPartSnapshot.FindModule(pcp, index)))
                    {
                        probeControlPoints.Add(pcp);
                    }
                }
            }
        }

        private int CountControllingCrew()
        {
            int numControl = 0;
            foreach (ProtoCrewMember crewMember in vessel.GetVesselCrew())
            {
                if (crewMember.HasEffect<FullVesselControlSkill>() && !crewMember.inactive)
                    ++numControl;
            }
            return numControl;
        }

        private void DetermineControl()
        {
            if (probeControlPoints.Count == 0) return;

            Profiler.BeginSample("RA DetermineControl");
            int numControl = CountControllingCrew();
            foreach (CommNet.ModuleProbeControlPoint pcp in probeControlPoints)
            {
                if (numControl >= pcp.minimumCrew || pcp.minimumCrew <= 0)
                    comm.isControlSource = true;
                if (pcp.multiHop)
                    comm.isControlSourceMultiHop = true;

                // Assume that control parts are closer to root than leaf nodes.
                // If both fields are true then no point in looking any further.
                if (comm.isControlSource && comm.isControlSourceMultiHop)
                    break;
            }
            Profiler.EndSample();
        }

        public List<RealAntenna> DiscoverAntennas()
        {
            ReleaseUnloadedAntennaTargets();
            antennaList.Clear();
            inactiveAntennas.Clear();
            (RACommNetScenario.Instance as RACommNetScenario)?.Network?.InvalidateCache();
            if (Vessel == null) return antennaList;
            if (Vessel.loaded)
            {
                foreach (Part part in vessel.parts)
                {
                    var moduleList = part.FindModulesImplementingReadOnly<ModuleRealAntenna>();
                    foreach (ModuleRealAntenna ant in moduleList)
                    {
                        if (ant.Condition == AntennaCondition.Enabled)
                        {
                            ant.RAAntenna.ParentNode = Comm;
                            if (DeployedLoaded(ant.part)) antennaList.Add(ant.RAAntenna);
                            else inactiveAntennas.Add(ant.RAAntenna);
                            ValidateAntennaTarget(ant.RAAntenna);
                        }
                    }
                }
                return antennaList;
            }

            if (Vessel.protoVessel != null)
            {
                foreach (ProtoPartSnapshot part in Vessel.protoVessel.protoPartSnapshots)
                {
                    foreach (ProtoPartModuleSnapshot snap in part.modules.Where(x => x.moduleName == ModuleRealAntenna.ModuleName))
                    {
                        bool _enabled = true;
                        string sState = null;
                        if (snap.moduleValues.TryGetValue(nameof(ModuleRealAntenna.Condition), ref sState))
                            _enabled = sState == AntennaCondition.Enabled.ToString();

                        // Doesn't get the correct PartModule if multiple, but the only impact is the name, which defaults to the part anyway.
                        if (_enabled && part.partInfo.partPrefab.FindModuleImplementingFast<ModuleRealAntenna>() is ModuleRealAntenna mra &&
                            mra.CanCommUnloaded(snap))
                        {
                            RealAntenna ra = new RealAntennaDigital(part.partPrefab.partInfo.title) { ParentNode = Comm, ParentSnapshot = snap };
                            ra.LoadFromConfigNode(snap.moduleValues);
                            if (DeployedUnloaded(part)) antennaList.Add(ra);
                            else inactiveAntennas.Add(ra);
                            ValidateAntennaTarget(ra);
                        }
                    }
                }
            }
            return antennaList;
        }

        // Antennas built from ProtoPartModuleSnapshots are recreated on every discovery.
        // Antennas owned by a ModuleRealAntenna release their target when the module is destroyed.
        private void ReleaseUnloadedAntennaTargets()
        {
            foreach (RealAntenna ra in antennaList)
            {
                if (ra.ParentSnapshot != null)
                    Targeting.AntennaTargetManager.ReleaseTarget(ra);
            }
            foreach (RealAntenna ra in inactiveAntennas)
            {
                if (ra.ParentSnapshot != null)
                    Targeting.AntennaTargetManager.ReleaseTarget(ra);
            }
        }

        private void ValidateAntennaTarget(RealAntenna ra)
        {
            if (ra.CanTarget && ra.Target?.Validate() != true)
                ra.SetDefaultTarget();
        }
        public static bool DeployedUnloaded(ProtoPartSnapshot part)
        {
            if (part.FindModule("ModuleDeployableAntenna") is ProtoPartModuleSnapshot deploySnap)
            {
                string deployState = string.Empty;
                deploySnap.moduleValues.TryGetValue("deployState", ref deployState);
                return deployState.Equals("EXTENDED");
            }
            return true;
        }
        public static bool DeployedLoaded(Part part) =>
            (part.FindModuleImplementingFast<ModuleDeployableAntenna>() is ModuleDeployableAntenna mda) ?
            mda.deployState == ModuleDeployablePart.DeployState.EXTENDED : true;

        private bool IsDeployedScienceCluster(Vessel v) => GetDeployedScienceCluster(v) != null;
        private DeployedScienceCluster GetDeployedScienceCluster(Vessel vessel)
        {
            DeployedScienceCluster cluster = null;
            if (vessel.vesselType == VesselType.DeployedScienceController)
            {
                var id = vessel.loaded ? vessel.rootPart.persistentId : vessel.protoVessel.protoPartSnapshots[0].persistentId;
                DeployedScience.Instance?.DeployedScienceClusters?.TryGetValue(id, out cluster);
            }
            return cluster;
        }
    }
}
