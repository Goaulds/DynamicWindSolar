using Colossal.UI.Binding;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal struct SolarPanelData
    {
        internal string Status, TrackerStatus;
        internal double SunHeight, CloudCover, CloudLoss, CloudLossPercent, Output, Rated;
        internal double SnowCover, SnowLoss, SnowLossPercent;
        internal double WorkerLoss, WorkerLossPercent;
        internal ForecastSystem.SolarOutlook? Outlook;

        internal static void WriteProperties(IJsonWriter writer, SolarPanelData? data)
        {
            writer.PropertyName("status");
            writer.Write(data?.Status ?? string.Empty);
            writer.PropertyName("trackerStatus");
            writer.Write(data?.TrackerStatus ?? string.Empty);
            WriteKnown(writer, "sunHeight", data?.SunHeight ?? double.NaN);
            WriteKnown(writer, "cloudCover", data?.CloudCover ?? double.NaN);
            WriteKnown(writer, "cloudLoss", data?.CloudLoss ?? double.NaN);
            WriteKnown(writer, "cloudLossPercent", data?.CloudLossPercent ?? double.NaN);
            WriteKnown(writer, "snowCover", data?.SnowCover ?? double.NaN);
            WriteKnown(writer, "snowLoss", data?.SnowLoss ?? double.NaN);
            WriteKnown(writer, "snowLossPercent", data?.SnowLossPercent ?? double.NaN);
            WriteKnown(writer, "workerLoss", data?.WorkerLoss ?? double.NaN);
            WriteKnown(writer, "workerLossPercent", data?.WorkerLossPercent ?? double.NaN);
            WriteKnown(writer, "output", data?.Output ?? double.NaN);
            WriteKnown(writer, "rated", data?.Rated ?? double.NaN);
            var outlook = data?.Outlook;
            WriteKnown(writer, "average", outlook?.Average ?? double.NaN);
            WriteKnown(writer, "max", outlook?.Max ?? double.NaN);
        }

        internal static void WriteKnown(IJsonWriter writer, string name, double value)
        {
            writer.PropertyName(name);
            if (math.isfinite(value))
                writer.Write(value);
            else
                writer.WriteNull();
        }
    }
}
