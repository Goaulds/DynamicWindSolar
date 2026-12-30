using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private const double MinimumWastedPower = 5 * UnitsPerMegawatt;
        private uint? m_WasteFrame, m_WasteSince;
        private double? m_WastedPower;
        private string m_WasteCause;
        private bool m_ShowWaste;

        private void ResetWastedPower()
        {
            m_WasteFrame = m_WasteSince = null;
            m_WastedPower = null;
            m_WasteCause = null;
            m_ShowWaste = false;
        }

        private void ReadWastedPower(uint frame, bool open, bool force)
        {
            if (!m_PowerFlow.ready || (m_RatedWind == 0 && m_RatedSolar == 0) || (!open && !m_PowerReady))
            {
                ResetWastedPower();
                return;
            }
            if (!open && m_Simulation.selectedSpeed == 0f)
                return;
            if (!(open && force) && m_WasteFrame is uint previous && frame >= previous && frame - previous < PowerRefreshFrames)
                return;
            if (m_WasteFrame is uint last && (frame < last || frame - last > 2 * PowerRefreshFrames))
                ResetWastedPower();
            bool firstStableReading = open && (m_RefreshOnOpen || !m_WasteFrame.HasValue) &&
                (m_RatedWind == 0 || !m_Weather.WindChangingQuickly);
            m_WasteFrame = frame;

            Entity source = m_PowerFlow.sourceNode;
            double available = 0, unused = 0;
            m_RouteQueue.Clear();
            m_RouteVisited.Clear();
            using var producers = m_Producers.ToEntityArray(Allocator.Temp);
            foreach (var producer in producers)
            {
                if (m_PreviousPowerAssetStates.TryGetValue(producer, out var state)
                    ? state.Pending || state.Inactive || !state.ProducerConnected
                    : PowerBuildingInactive(producer) || m_TurbineSystem.ReadDisconnectionStatus(producer) != null)
                    continue;
                if (!TryReadProducerEdge(producer, out var edge) || edge.m_Start != source || edge.m_Capacity <= 0 ||
                    !HasPowerLink(edge.m_End))
                    continue;

                // Producer flow equals fulfilled city demand + export + battery charging
                // minus battery discharge and imports. Subtract it from available generation
                // on the same edge to keep the balance on a single flow update.
                available += edge.m_Capacity;
                unused += edge.m_Capacity - math.clamp(edge.m_Flow, 0, edge.m_Capacity);
                if (edge.m_Flow < edge.m_Capacity && m_RouteVisited.Add(edge.m_End))
                    m_RouteQueue.Enqueue(edge.m_End);
            }

            if (available == 0)
            {
                ResetWastedPower();
                return;
            }

            m_WastedPower = unused / UnitsPerMegawatt;
            if (unused < MinimumWastedPower || unused < available * 0.03)
                m_ShowWaste = false;
            if (unused >= MinimumWastedPower && unused >= available * 0.05)
            {
                m_WasteSince ??= frame;
                m_ShowWaste |= firstStableReading || frame - m_WasteSince.Value >= PowerRefreshFrames;
            }
            else
                m_WasteSince = null;
            m_WasteCause = m_ShowWaste || m_WasteSince.HasValue ? ReadWasteCause() : null;
        }

        private string ReadWasteCause()
        {
            Entity source = m_PowerFlow.sourceNode, sink = m_PowerFlow.sinkNode;
            bool connected = false, exportPath = false, allExportsFull = true;
            using var nodes = m_TradeNodes.ToEntityArray(Allocator.Temp);
            foreach (var outside in nodes)
            {
                bool terminalFull = false;
                foreach (var link in EntityManager.GetBuffer<ConnectedFlowEdge>(outside, true))
                    if (TryReadPowerEdge(link.m_Edge, out var edge) && edge.m_End == sink && edge.m_Start == outside)
                        terminalFull |= edge.m_Capacity > 0 && edge.m_Flow >= edge.m_Capacity;

                foreach (var link in EntityManager.GetBuffer<ConnectedFlowEdge>(outside, true))
                {
                    if (!TryReadPowerEdge(link.m_Edge, out var edge) || edge.m_Start == source || edge.m_End == sink)
                        continue;
                    connected = true;
                    if (edge.m_Capacity <= 0 || edge.isDisconnected)
                        continue;
                    Entity next = FollowPowerEdge(edge, outside, reverse: true);
                    if (next == Entity.Null)
                        continue;
                    exportPath = true;
                    allExportsFull &= terminalFull || FlowToward(edge, outside) >= edge.m_Capacity;
                }
            }
            if (!connected && m_PowerTrade.import == 0 && m_PowerTrade.export == 0)
                return "unconnected";

            // Only a saturated edge reachable from unused generation can explain the loss.
            bool internalLimit = false, borderLimit = false;
            while (m_RouteQueue.Count > 0)
            {
                Entity node = m_RouteQueue.Dequeue();
                bool outside = EntityManager.HasComponent<TradeNode>(node);
                if (!EntityManager.HasBuffer<ConnectedFlowEdge>(node))
                    continue;
                foreach (var link in EntityManager.GetBuffer<ConnectedFlowEdge>(node, true))
                {
                    if (!TryReadPowerEdge(link.m_Edge, out var edge) || edge.m_Capacity <= 0 || edge.isDisconnected)
                        continue;
                    Entity next = FollowPowerEdge(edge, node, reverse: false);
                    if (next == Entity.Null || next == source)
                        continue;
                    bool full = FlowToward(edge, next) >= edge.m_Capacity;
                    if (outside)
                        borderLimit |= next == sink && full;
                    else if (next != sink)
                    {
                        if (full)
                        {
                            if (EntityManager.HasComponent<TradeNode>(next))
                                borderLimit = true;
                            else
                                internalLimit |= edge.isBottleneck;
                        }
                        else if (m_RouteVisited.Add(next))
                            m_RouteQueue.Enqueue(next);
                    }
                }
            }

            bool exportLimit = exportPath && allExportsFull && borderLimit && m_PowerTrade.export > 0;
            if (internalLimit && !exportLimit)
                return "bottleneck";
            return exportLimit && !internalLimit ? "export" : "unknown";
        }

        private static double FlowToward(ElectricityFlowEdge edge, Entity node) =>
            node == edge.m_End ? edge.m_Flow : -(double)edge.m_Flow;
    }
}
