using System;
using System.Text.Json;
using System.Threading.Tasks;
using ArcGISProMCP.Bridge;
using GeoCartoBridge;

namespace ArcGISProMCP.Commands
{
    /// <summary>
    /// Academic cartography commands ported from GeoCarto-Pro (MIT).
    ///
    /// The GeoCarto operations take the same JSON body their HTTP bridge
    /// received, so they are exposed here unchanged: every command forwards
    /// the MCP tool arguments as a JSON object to the matching ProOperations
    /// method. Errors stay typed: a BridgeException becomes an ordinary
    /// command failure carrying its GeoCarto error code.
    /// </summary>
    internal static class GeoCartoCommands
    {
        private const string Group = "cartography";

        private static readonly JsonElement EmptyBody =
            JsonDocument.Parse("{}").RootElement.Clone();

        public static void Register()
        {
            CommandRouter.RegisterAsync("assemble_academic_layout", Group,
                "Assemble a native academic layout: neatline, title, legend, scale bar, "
                + "north arrow and optional locator/graticule.",
                p => Run(p, (op, body) => op.AssembleAcademicLayoutAsync(body)));

            CommandRouter.RegisterAsync("assemble_multipanel_layout", Group,
                "Assemble a multi-panel academic layout: study triple/pair/inset or "
                + "small-multiples grid with shared decor.",
                p => Run(p, (op, body) => op.AssembleMultipanelLayoutAsync(body)));

            CommandRouter.RegisterAsync("inspect_layout", Group,
                "Inspect a layout element by element: coordinates, font and native "
                + "scalebar/north-arrow/legend/graticule settings.",
                p => Run(p, (op, body) => op.InspectLayoutAsync(body)));

            CommandRouter.RegisterAsync("get_active_context", "view",
                "Report the active ArcGIS Pro view: layout or map, name, active "
                + "map frame and selected layout elements.",
                p => Run(p, (op, body) => op.GetActiveContextAsync(body)));

            CommandRouter.RegisterAsync("activate_view", "view",
                "Activate an existing layout or map view, reusing an open pane "
                + "when possible. Pass layout_name or map_name.",
                p => Run(p, (op, body) => op.ActivateViewAsync(body)));

            CommandRouter.RegisterAsync("tweak_layout_element", Group,
                "Edit one existing layout element in place: position, text, visibility "
                + "and native typography/surround style.",
                p => Run(p, (op, body) => op.TweakLayoutElementAsync(body)));

            CommandRouter.RegisterAsync("batch_tweak_layout", Group,
                "Apply several in-place layout edits in one transaction, selecting by "
                + "name, name list, or kind/prefix/suffix match.",
                p => Run(p, (op, body) => op.BatchTweakLayoutAsync(body)));

            CommandRouter.RegisterAsync("add_layout_picture_card", Group,
                "Embed a local image on a layout at a millimetre rect, optionally "
                + "behind a framed card.",
                p => Run(p, (op, body) => op.AddLayoutPictureAsync(body)));

            CommandRouter.RegisterAsync("save_layout_template", Group,
                "Save a live layout as a reusable .pagx template.",
                p => Run(p, (op, body) => op.SaveLayoutTemplateAsync(body)));

            CommandRouter.RegisterAsync("style_layer", Group,
                "Apply an academic CIM style to a layer: classified/stretch raster, "
                + "hatched or graduated polygons, point markers and line symbols, "
                + "with optional labels and blend mode.",
                p => Run(p, (op, body) => op.StyleLayerAsync(body)));

            CommandRouter.RegisterAsync("create_layout_from_template", Group,
                "Create a layout from a .pagx template (or a blank page at a given "
                + "size in millimetres) and open it.",
                p => Run(p, (op, body) => op.CreateLayoutAsync(body)));

            CommandRouter.RegisterAsync("ensure_project", Group,
                "Open an existing .aprx or create one if missing, optionally "
                + "switching away from the currently open project.",
                p => Run(p, (op, body) => op.EnsureProjectAsync(body)));

            CommandRouter.RegisterAsync("add_layer_styled", Group,
                "Add data or a service URL to a map with cartography options: "
                + "layer name, visibility, transparency, blend mode and top/bottom position.",
                p => Run(p, (op, body) => op.AddLayerAsync(body)));
        }

        /// <summary>
        /// Forward the tool arguments (already validated by the Python-side
        /// catalog descriptions) to a GeoCarto operation. The Pro SDK call
        /// itself dispatches to the Main CIM Thread inside ProOperations, so
        /// this handler does not need CommandRouter's queued-task wrapping.
        /// </summary>
        private static async Task<object> Run(
            Params parameters, Func<ProOperations, JsonElement, Task<object>> operation)
        {
            var root = parameters.Root;
            var body = root.ValueKind == JsonValueKind.Object ? root : EmptyBody;
            try
            {
                return await operation(new ProOperations(), body).ConfigureAwait(false);
            }
            catch (BridgeException error)
            {
                throw new InvalidOperationException(
                    $"{error.Code}: {error.Message}", error);
            }
        }
    }
}
