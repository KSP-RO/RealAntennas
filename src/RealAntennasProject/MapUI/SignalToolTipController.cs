using CommNet;
using System.Collections.Generic;

namespace RealAntennas.MapUI
{
    class SignalToolTipController : TooltipController_SignalStrength
    {
        private readonly List<Tooltip_SignalStrengthItem> items = new List<Tooltip_SignalStrengthItem>();

        public void Copy(TooltipController_SignalStrength tt)
        {
            prefab = tt.prefab;
            itemPrefab = tt.itemPrefab;
            TooltipPrefabInstance = tt.TooltipPrefabInstance;
            TooltipPrefabInstanceTransform = tt.TooltipPrefabInstanceTransform;
            TooltipPrefabType = tt.TooltipPrefabType;
            useGUILayout = tt.useGUILayout;
        }

        protected override void Awake()
        {
            base.Awake();
            name = "RealAntennasSignalIcon";
        }

        protected override void UpdateList()
        {
            if (FlightGlobals.ActiveVessel.Connection?.Comm is RACommNode comm &&
                FlightGlobals.ActiveVessel.Connection?.ControlPath is CommPath path)
            {
                int count = path.Count;
                while (items.Count > count)
                {
                    int last = items.Count - 1;
                    if (items[last] != null)
                        Destroy(items[last].gameObject);
                    items.RemoveAt(last);
                }
                while (items.Count < count)
                {
                    Tooltip_SignalStrengthItem x = Instantiate(itemPrefab);
                    x.transform.SetParent(tooltip.listParent, false);
                    items.Add(x);
                }

                // Path hops are copies oriented from the vessel outward: start sends, Fwd* is toward end.
                for (int i = 0; i < count; i++)
                {
                    CommLink hop = path[i];
                    string text = hop is RACommLink raHop
                        ? $"{hop.end.displayName}: {RATools.PrettyPrintDataRate(raHop.FwdDataRate)}"
                        : hop.end.displayName;
                    items[i].Setup(hop.signal, text);
                    items[i].transform.SetAsLastSibling();
                }
                if (count > 0 && path.First is CommLink link1)
                {
                    if (link1 is RACommLink raLink)
                    {
                        double rate = (comm.Net as RACommNetwork).MaxDataRateToHome(comm);
                        double txMetric = raLink.start.Equals(comm) ? raLink.FwdMetric : raLink.RevMetric;
                        double rxMetric = raLink.start.Equals(comm) ? raLink.RevMetric : raLink.FwdMetric;
                        tooltip.title.SetText($"Signal (Tx/Rx) : {txMetric * 100:F0}%/{rxMetric*100:F0}%  -  {RATools.PrettyPrintDataRate(rate)}");
                    }
                }
            }
        }

        protected override void ClearList()
        {
            foreach (Tooltip_SignalStrengthItem item in items)
            {
                if (item != null)
                    Destroy(item.gameObject);
            }
            items.Clear();
        }
    }
}
