using CommNet;
using System;
using System.Collections.Generic;

namespace RealAntennas.Network
{
    // Shortest route from every node to its nearest home.
    // Built by running Dijkstra once backwards from all homes. Each node gets the same cost
    // as a separate RACommNetwork.FindClosestWhere(node, path, IsHome) search would give.
    // The routes stay as built until the next Clear or Build, even if links change in between.
    internal class HomeTree
    {
        private readonly Dictionary<RACommNode, int> indexOf = new Dictionary<RACommNode, int>();
        private readonly PathHeap<int> heap = new PathHeap<int>();

        // Per node: cost to the nearest home, the next node toward it and the link to that node.
        // next is -1 for homes and for nodes with no route home.
        private RACommNode[] nodes = new RACommNode[0];
        private double[] cost = new double[0];
        private int[] next = new int[0];
        private RACommLink[] link = new RACommLink[0];
        private bool[] done = new bool[0];
        private int count;

        public bool IsBuilt { get; private set; }

        public void Clear()
        {
            Array.Clear(nodes, 0, count);
            Array.Clear(link, 0, count);
            indexOf.Clear();
            count = 0;
            IsBuilt = false;
        }

        public void Build(List<CommNode> networkNodes, int minRelayTL)
        {
            Clear();
            EnsureCapacity(networkNodes.Count);
            heap.Clear();
            foreach (CommNode cn in networkNodes)
            {
                if (!(cn is RACommNode node) || indexOf.ContainsKey(node))
                    continue;
                int i = count++;
                indexOf.Add(node, i);
                nodes[i] = node;
                next[i] = -1;
                link[i] = null;
                done[i] = false;
                if (node.isHome)
                {
                    cost[i] = 0;
                    heap.Push(i, 0);
                }
                else
                    cost[i] = double.PositiveInfinity;
            }

            while (heap.Count > 0)
            {
                PathHeap<int>.Entry entry = heap.Pop();
                int v = entry.item;
                if (done[v] || entry.cost > cost[v])
                    continue;
                done[v] = true;
                RACommNode vNode = nodes[v];
                double vCost = cost[v];
                bool vIsHome = vNode.isHome;
                foreach (KeyValuePair<CommNode, CommLink> kvp in vNode)
                {
                    if (kvp.Key is RACommNode uNode && kvp.Value is RACommLink l
                        && indexOf.TryGetValue(uNode, out int u) && !done[u])
                    {
                        // Signal goes from u to v. v must be able to relay unless it is home.
                        bool fwd = l.start == uNode;
                        if ((fwd ? l.FwdAntennaRx : l.RevAntennaRx) is RealAntenna rxAntenna
                            && (vIsHome || rxAntenna.TechLevelInfo.Level >= minRelayTL))
                        {
                            double newCost = vCost + (fwd ? l.FwdCost : l.RevCost);
                            if (cost[u] > newCost)
                            {
                                cost[u] = newCost;
                                next[u] = v;
                                link[u] = l;
                                heap.Push(u, newCost);
                            }
                        }
                    }
                }
            }
            heap.Clear();
            IsBuilt = true;
        }

        // Returns false if the node was not in the network when the tree was built.
        // Otherwise found tells whether the node has a route home, and path is filled with that route.
        public bool TryFindHome(RACommNode start, CommPath path, out bool found)
        {
            found = false;
            if (!indexOf.TryGetValue(start, out int i))
                return false;
            path?.Clear();
            if (double.IsPositiveInfinity(cost[i]))
                return true;
            found = true;
            if (path != null)
            {
                for (; next[i] >= 0; i = next[i])
                {
                    // Like stock, each hop is a new link object oriented from the start node toward home.
                    var hop = new RACommLink();
                    hop.Copy(link[i]);
                    if (hop.a != nodes[i])
                        hop.SwapEnds();
                    path.Add(hop);
                }
                path.UpdateFromPath();
            }
            return true;
        }

        private void EnsureCapacity(int n)
        {
            if (nodes.Length >= n)
                return;
            int size = Math.Max(n, nodes.Length * 2);
            nodes = new RACommNode[size];
            cost = new double[size];
            next = new int[size];
            link = new RACommLink[size];
            done = new bool[size];
        }
    }
}
