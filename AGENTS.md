# Repository skills

Project skills are in [`.agents/skills/`](.agents/skills/). If your agent discovers skills there, invoke them by name. Otherwise, list `.agents/skills/*/SKILL.md`, read the matching file before using the skill, and resolve its bundled references, scripts, and assets from that skill's directory. In a client that doesn't load repository instructions, point the agent to the same directory or attach the relevant `SKILL.md`.

Graphify also uses the `graphify` CLI. Install it where your agent runs with `uv tool install graphifyy` or `pipx install graphifyy`.

## Upstream snapshots

| Source | Revision | Contents |
| --- | --- | --- |
| [mattpocock/skills](https://github.com/mattpocock/skills) | `6634aff3416b6cd9cc6ac825ab68349096ff35eb` | 39 skills, including the upstream in-progress skills |
| [Graphify-Labs/graphify](https://github.com/Graphify-Labs/graphify) | `05849b4d4fca94a4cba8b70501346720246106ed` | `graphify` |
| [cathrynlavery/diagram-design](https://github.com/cathrynlavery/diagram-design) | `95425ddeaa260935288e498ac36f1a8a7cbd90e6` | `diagram-design` |

Upstream licenses and notices are in [`.agents/licenses/`](.agents/licenses/).
