> Agents: stop here unless you were sent to this file for context on this feature or change.

# API schema names

Jellyfin builds `/api-docs/openapi.json` from every loaded controller, plugins' included, and names
each schema by the type's short name. Two types with one name make the whole document answer 500,
while every other endpoint keeps working. KasuMeta 1.0.0 to 1.4.0 did this with `ItemCounts`.

`KM0002` compares the types KasuMeta's controllers expose with the Jellyfin packages the build
references. It can't see types declared inside `Jellyfin.Api`, which isn't on NuGet, or in other
plugins.

To cover those, install the built plugin on a real server and request the document. Check that the
log says `Loaded plugin: KasuMeta`: without the plugin the answer is 200 too. On a 500, the log
names both types after `The same schemaId is already used for type`.
