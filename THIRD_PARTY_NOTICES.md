# Third-party notices

This project incorporates code from **GeoCarto-Pro** v0.8.1
(commit `0299961cc0221935ae49cb615aee12b34b752cf1`),
<https://github.com/kongchenxu792-cell/GeoCarto-Pro>.

Ported files (C# add-in, `addin/ArcGISProMCP/GeoCarto/`):

- `BridgeContract.cs`
- `BridgeEnvironment.cs`
- `IProOperationExecutor.cs`
- `ProOperations.cs`
- `AcademicLayoutBuilder.cs`
- `MultipanelLayoutBuilder.cs`
- `LayoutEditEngine.cs`

Vendored Python engine (`addin/ArcGISProMCP/GeoCarto/python/geocarto_pro/`),
embedded in the add-in and extracted at run time:

- the `geocarto_pro` package (`mcp_server.py`, `classify_engine.py`,
  `cartography_presets.py`, `cartography_rules.py`, `map_qa_checker.py`,
  `layout_optimizer.py`, `standalone_renderer.py`, `template_presets.py`,
  `terrain_profile.py`, `water_context.py`, `spatial_evolution.py`,
  `admin_boundary_engine.py`, `cloud_data_engine.py`, `pro_http_bridge.py`,
  `_paths.py`, `__init__.py`)
- `assets/academic-templates.json`, `assets/cartography-rules.json`,
  `assets/china-water-context.json`, `assets/journal-presets.json`

Adapted in `addin/ArcGISProMCP/Commands/GeoCartoCommands.cs` and
`GeoCartoPythonCommands.cs`: GeoCarto's HTTP bridge operations are registered as
MCP commands in this add-in's command router instead of running a second HTTP
server; the Python tools run in ArcGIS Pro's own Python through
`management.CalculateValue`.

GeoCarto-Pro is distributed under the MIT License:

```
MIT License

Copyright (c) 2026 GeoCarto-Pro Contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

The combined work remains licensed under the GNU Affero General Public License
v3.0 or later, as described in `LICENSE` and `NOTICE`.
