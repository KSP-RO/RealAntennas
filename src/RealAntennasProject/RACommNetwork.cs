using CommNet;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Profiling;
using System.Text;

namespace RealAntennas
{
    public class RACommNetwork : CommNetwork
    {
        protected static readonly string ModTag = "[RealAntennasCommNetwork]";

        private float lastRun = 0f;
        private readonly System.Diagnostics.Stopwatch RebuildStopWatch = new System.Diagnostics.Stopwatch();
        private readonly System.Diagnostics.Stopwatch PathfindWatch = new System.Diagnostics.Stopwatch();
        private readonly System.Diagnostics.Stopwatch PrecomputeLateWatch = new System.Diagnostics.Stopwatch();
        private readonly System.Diagnostics.Stopwatch tempWatch = new System.Diagnostics.Stopwatch();
        internal readonly Precompute.Precompute precompute = new Precompute.Precompute();

        public List<CommNode> Nodes { get => nodes; }
        public RealAntenna DebugAntenna => connectionDebugger?.antenna;
        public Network.ConnectionDebugger connectionDebugger = null;
        public readonly EventVoid NetworkUpdateComplete = new EventVoid("Network Rebuild Complete");

        // Fired during each network rebuild, after RealAntennas has made its own links and before the
        // home tree is built. Subscribers add their own links by calling MakeLink on the given network.
        // Static so that subscriptions survive the network being recreated. See docs/LinkInjection.md.
        public static readonly EventData<RACommNetwork> InjectLinks = new EventData<RACommNetwork>("RealAntennas.InjectLinks");

        public double LastUpdateUT { get; private set; } = 0;

        // True when a node was added or removed since the precompute data was last initialized.
        // The precompute data refers to nodes by their index in the node list, so it is stale once the list changes.
        public bool NodeListChanged { get; private set; }
        public void ClearNodeListChanged() => NodeListChanged = false;

        public override CommNode Add(CommNode conn)
        {
            if (!(conn is RACommNode))
            {
                Debug.LogWarning($"{ModTag} Wrong commnode type, so ignoring.");
                return conn;
            }
            NodeListChanged = true;
            return base.Add(conn);
        }

        public override bool Remove(CommNode conn)
        {
            NodeListChanged = true;
            return base.Remove(conn);
        }

        protected override bool SetNodeConnection(CommNode a, CommNode b)
        {
            Debug.LogError($"[RACommNetwork] SetNodeConnection called, but it should never be!");
            return false;
        }

        protected override void PostUpdateNodes()
        {
            if (TimeToValidate()) { Validate(); LogState(); }
            base.PostUpdateNodes();
        }

        protected override bool TryConnect(CommNode a, CommNode b, double distance, bool aCanRelay = true, bool bCanRelay = true, bool bothRelay = true)
        {
            Debug.LogError($"[RACommNetwork] TryConnect called, but it should never be!");
            return false;
        }

        public void MakeLink(RealAntenna fwdTx,
                               RealAntenna fwdRx,
                               RealAntenna revTx,
                               RealAntenna revRx,
                               RACommNode a,
                               RACommNode b,
                               double distance,
                               double FwdDataRate,
                               double RevDataRate,
                               double FwdBestDataRate,
                               double FwdMetric,
                               double RevMetric
                               )
        {
            RACommLink link = Connect(a, b, distance) as RACommLink;
            link.aCanRelay = true;
            link.bCanRelay = true;      // All antennas can relay.
            link.bothRelay = link.aCanRelay && link.bCanRelay;

            link.FwdAntennaTx = fwdTx;
            link.FwdAntennaRx = fwdRx;
            link.RevAntennaTx = revTx;
            link.RevAntennaRx = revRx;
            link.FwdDataRate = FwdDataRate;
            link.RevDataRate = RevDataRate;
            link.cost = link.CostFunc((FwdDataRate + RevDataRate) / 2);
            link.FwdMetric = FwdMetric;
            link.RevMetric = RevMetric;
            if (FwdBestDataRate < FwdDataRate)
                Debug.LogWarning($"{ModTag} Detected actual rate {FwdDataRate} greater than expected max {FwdBestDataRate} for antennas {link.FwdAntennaTx} and {link.FwdAntennaRx}");

            link.Update(Math.Min(link.FwdMetric, link.RevMetric));
        }

        protected override CommLink Connect(CommNode a, CommNode b, double distance)
        {
            a.TryGetValue(b, out CommLink foundLink);
            if (foundLink == null)
            {
                foundLink = new RACommLink();
                foundLink.Set(a, b, 0, 0);
                Links.Add(foundLink);
                a.Add(b, foundLink);
                b.Add(a, foundLink);
            }
            return foundLink;
        }

        private bool TimeToValidate()
        {
            bool res = RACommNetScenario.debugWalkLogging && (Time.timeSinceLevelLoad > lastRun + RACommNetScenario.debugWalkInterval);
            if (res) lastRun = Time.timeSinceLevelLoad;
            return res;
        }

        public int HopsToHome(RACommNode start)
        {
            CommPath path = new CommPath();
            if ((start == null) || !FindHome(start, path)) return -1;
            return path.Count;
        }

        public double MaxDataRateToHome(RACommNode start)
        {
            CommPath path = new CommPath();
            if ((start == null) || !FindHome(start, path)) return 0;
            return MaxDataRate(path);
        }

        // Lowest data rate along a path from FindHome or FindClosestWhere.
        // Path hops point away from the start node, so the forward rate is the rate along the path.
        internal static double MaxDataRate(CommPath path)
        {
            double dataRate = double.MaxValue;
            foreach (CommLink hop in path)
            {
                if (hop is RACommLink raHop)
                    dataRate = Math.Min(dataRate, raHop.FwdDataRate);
            }
            return dataRate;
        }
        private bool calculating = false;

        private bool IsPaused => (KSCPauseMenu.Instance && KSCPauseMenu.Instance.enabled) || (PauseMenu.exists && PauseMenu.isOpen);
        public virtual void StartRebuild(bool compute)
        {
            isDirty = false;
            calculating = compute;
            if (OnNetworkPreUpdate is Action)
                OnNetworkPreUpdate();
            PreUpdateNodes();
            UpdateOccluders();
            if (compute)
            {
                Profiler.BeginSample("RealAntennas StartRebuild");
                tempWatch.Reset();
                tempWatch.Start();
                precompute.DoThings();
                tempWatch.Stop();
                Profiler.EndSample();
                (RACommNetScenario.Instance as RACommNetScenario).metrics.AddMeasurement("EarlyRebuild", tempWatch.Elapsed.TotalMilliseconds);
            }
        }
        public virtual void CompleteRebuild()
        {
            if (calculating)
            {
                Profiler.BeginSample("RealAntennas CompleteRebuild");
                tempWatch.Reset();
                tempWatch.Start();
                PrecomputeLateWatch.Reset();
                PrecomputeLateWatch.Start();
                calculating = false;
                // The old tree describes links that UpdateNetwork is about to replace.
                homeTree.Clear();
                Profiler.BeginSample("RealAntennas CompleteRebuild.UpdateNetwork");
                UpdateNetwork();
                Profiler.EndSample();
                PrecomputeLateWatch.Stop();
                LastUpdateUT = Planetarium.GetUniversalTime();
                Profiler.BeginSample("RealAntennas CompleteRebuild.InjectLinks");
                InjectLinks.Fire(this);
                Profiler.EndSample();
                // Wormhole Signal Bridge adds its links in NetworkUpdateComplete, so the home tree is built after it.
                // Once it uses InjectLinks, NetworkUpdateComplete can move after the tree build.
                NetworkUpdateComplete.Fire();
                Profiler.BeginSample("RealAntennas CompleteRebuild.BuildHomeTree");
                BuildHomeTree();
                Profiler.EndSample();
                PostUpdateNodes();
                if (OnNetworkPostUpdate is Action)
                    OnNetworkPostUpdate();
                tempWatch.Stop();
                Profiler.EndSample();
                (RACommNetScenario.Instance as RACommNetScenario).metrics.AddMeasurement("Precompute LateRebuild", PrecomputeLateWatch.Elapsed.TotalMilliseconds);
                (RACommNetScenario.Instance as RACommNetScenario).metrics.AddMeasurement("Full LateRebuild", tempWatch.Elapsed.TotalMilliseconds);
            }
        }

        // Call this to abort a pre-computation pass that has already started.
        // Main use case is the node list changed during processing, ie a vessel was created or destroyed.
        public virtual void Abort()
        {
            calculating = false;
            precompute.Abort();
        }

        // Waits for any running jobs and frees all native memory. The network can't be used after this.
        public void Destroy()
        {
            calculating = false;
            precompute.Destroy();
        }

        protected override void UpdateNetwork()
        {
            //base.UpdateNetwork();
            precompute.Complete(this);
        }

        public void DoDisconnect(CommNode a, CommNode b) => Disconnect(a, b, true);

        public override void Rebuild()
        {
            // Base behavior is:
            // set isDirty = false
            // this?.OnNetworkPreUpdate()
            // this.PreUpdateNodes();
            // this.UpdateOccluders();
            // -- This far is fine

            // -- This should be deferred.
            // this.UpdateNetwork();
            // this.PostUpdateNodes();
            // this?.OnNetworkPostUpdate();

            if (!IsPaused)
            {
                Profiler.BeginSample("RealAntennas CommNetwork Rebuild");
                RebuildStopWatch.Reset();
                RebuildStopWatch.Start();
                base.Rebuild();
                RebuildStopWatch.Stop();
                Profiler.EndSample();
                (RACommNetScenario.Instance as RACommNetScenario).metrics.AddMeasurement("Rebuild", RebuildStopWatch.Elapsed.TotalMilliseconds);
            }
        }

        protected string CommNodeWalk()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append($"{ModTag} CommNode walk");
            foreach (RACommNode item in nodes)
            {
                sb.Append($"\n{item.DebugToString()}");
            }
            return sb.ToStringAndRelease();
        }

        protected string CommLinkWalk()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append($"{ModTag} CommLink walk");
            foreach (CommLink item in Links)
            {
                sb.Append($"\n{item}");
            }
            return sb.ToStringAndRelease();
        }

        public void Validate()
        {
            foreach (Vessel v in FlightGlobals.Vessels)
            {
                if (v.Connection?.Comm is RACommNode vcn && !nodes.Contains(vcn))
                {
                    Debug.LogWarning($"{ModTag} Vessel {v} had commnode {vcn} not in the node list.");
                    Add(vcn);
                }
            }
            CheckNodeConsistency();
        }

        public void CheckNodeConsistency()
        {
            foreach (var home in RACommNetScenario.EnabledStations)
            {
                home.CheckNodeConsistency();
            }

            foreach (var link in from RACommNode node in Nodes
                                 from link in node.Values
                                 where !(Nodes.Contains(link.start) && Nodes.Contains(link.end))
                                 select link)
            {
                Debug.LogWarning($"{ModTag} Found defunct link {link}");
            }
        }

        public void LogState()
        {
            Debug.Log(CommNodeWalk());
            Debug.Log(CommLinkWalk());
        }

        #region Pathfinding
        /*
        public override bool FindPath(CommNode start, CommPath path, CommNode end)
        {
            return base.FindPath(start, path, end);
        }
        */

        private readonly Network.PathHeap<RACommNode> pathHeap = new Network.PathHeap<RACommNode>();

        // A node is finalized in the current search when its pathfindVisitId equals this.
        private int pathfindSearchId;

        // Cached so that each pathfinding call does not allocate a new delegate.
        private static readonly Func<CommNode, CommNode, bool> isHomeFunc = IsHome;
        private static readonly Func<CommNode, CommNode, bool> isControlSourceFunc = IsControlSource;

        // Shortest route home for every node, built once per rebuild after all links are made.
        private readonly Network.HomeTree homeTree = new Network.HomeTree();

        // FindHome answers from the home tree. It falls back to a live search for a node added after
        // the last rebuild, or while a rebuild is in progress.
        public override bool FindHome(CommNode from, CommPath path = null)
        {
            if (from is RACommNode start && homeTree.TryFindHome(start, path, out bool found))
                return found;
            LogHomeTreeMiss(from);
            return FindClosestWhere(from, path, isHomeFunc) != null;
        }

        private void BuildHomeTree()
        {
            PathfindWatch.Reset();
            PathfindWatch.Start();
            homeTree.Build(Nodes, RACommNetScenario.minRelayTL);
            PathfindWatch.Stop();
            (RACommNetScenario.Instance as RACommNetScenario).metrics.AddMeasurement("HomeTree", PathfindWatch.Elapsed.TotalMilliseconds);
        }

        // A few misses are expected, e.g. for a new vessel before the next rebuild.
        // A steady stream of them means something keeps asking at the wrong time.
        private void LogHomeTreeMiss(CommNode from)
        {
            string reason = !(from is RACommNode) ? "it is not a RACommNode"
                : homeTree.IsBuilt ? "it was added after the last rebuild"
                : "no home tree yet, or a rebuild is in progress";
            Debug.Log($"{ModTag} FindHome used a live search for {from?.displayName}, because {reason}.");
        }

        public override bool FindClosestControlSource(CommNode from, CommPath path = null) =>
            FindClosestWhere(from, path, isControlSourceFunc) != null;

        public override CommNode FindClosestWhere(CommNode cnStart, CommPath path, Func<CommNode, CommNode, bool> where)
        {
            if (!(cnStart is RACommNode start && where != null))
                return base.FindClosestWhere(cnStart, path, where);
            Profiler.BeginSample("RealAntennas.FindClosestWhere");
            PathfindWatch.Reset();
            PathfindWatch.Start();
            path?.Clear();
            int searchId = ++pathfindSearchId;
            foreach (RACommNode racn in Nodes)
            {
                racn.bestCost = (racn == start) ? 0 : double.PositiveInfinity;
                racn.bestLink = null;
                racn.bestLinkNode = null;
            }
            pathHeap.Clear();
            pathHeap.Push(start, 0);
            int minRelayTL = RACommNetScenario.minRelayTL;
            bool found = false;
            RACommNode candidate = null;
            while (!found && pathHeap.Count > 0)
            {
                Network.PathHeap<RACommNode>.Entry entry = pathHeap.Pop();
                RACommNode popped = entry.item;
                if (popped.pathfindVisitId == searchId || entry.cost > popped.bestCost)
                    continue;
                candidate = popped;
                candidate.pathfindVisitId = searchId;
                if (!(found = where(start, candidate)))
                {
                    double candidateCost = candidate.bestCost;
                    foreach (KeyValuePair<CommNode, CommLink> kvp in candidate)
                    {
                        if (kvp.Key is RACommNode node && node.pathfindVisitId != searchId && kvp.Value is RACommLink link)
                        {
                            bool fwd = link.start == candidate;
                            // Skip if the peer is unable to relay and is also not the destination
                            if ((fwd ? link.FwdAntennaRx : link.RevAntennaRx) is RealAntenna rxAntenna
                                && (rxAntenna.TechLevelInfo.Level >= minRelayTL || where(start, node)))
                            {
                                double newCost = candidateCost + (fwd ? link.FwdCost : link.RevCost);
                                if (node.bestCost > newCost)
                                {
                                    node.bestCost = newCost;
                                    node.bestLink = link;
                                    node.bestLinkNode = candidate;
                                    pathHeap.Push(node, newCost);
                                }
                            }
                        }
                    }
                }
            }
            pathHeap.Clear();
            if (found)
            {
                CommNode n = candidate;
                while (n is RACommNode && n != start)
                {
                    var link = new RACommLink();
                    link.Copy(n.bestLink as RACommLink);
                    if (link.a == n)
                        link.SwapEnds();
                    path?.Insert(0, link);
                    n = n.bestLinkNode as RACommNode;
                }
                path?.UpdateFromPath();
            }
            PathfindWatch.Stop();
            (RACommNetScenario.Instance as RACommNetScenario).metrics.AddMeasurement("Pathfinding", PathfindWatch.Elapsed.TotalMilliseconds);
            Profiler.EndSample();
            return found ? candidate : null;
        }
        #endregion
    }
}
