using System.Globalization;
using System.Text.Json.Nodes;

namespace PerfWin;

public static class JsonNumbers
{
    /// <summary>Any JSON number as a double, whatever type it was stored as.</summary>
    public static double Num(this JsonNode node) => double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture);
}
