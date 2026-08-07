| `Version` | `Update Notes`                                                                          |
|-----------|-----------------------------------------------------------------------------------------|
| 1.0.9     | - Fixed runtime `MethodAccessException` failures in durability protection, knowledge commands, and ConsolePanel access. <br> - Compiled against Valheim's runtime assemblies so inaccessible member references are caught during builds. |
| 1.0.8     | - Made local game deployment opt-in and unified build path resolution. <br> - Fixed YAML itemset replacement restoration and isolated EpicLoot/Jewelcrafting API failures. <br> - Hardened admin revalidation, config/YAML reloads, shutdown cleanup, knowledge indexing, and ConsolePanel refresh state. |
| 1.0.7     | - Added admin-only Prefab Profiling hover diagnostics with prefab, ZDO, creator, owner, and component details. <br> - Reduced repeated knowledge and itemset work, and hardened temporary state restoration. <br> - Hardened Release manifest updates and package staging validation. |
| 1.0.6     | - Reduced repeated admin-only feature gating. <br> - Clarified YAML itemset reload state tracking. <br> - Consolidated ConsolePanel selection refresh flow. |
| 1.0.5     | - Added admin-only crafting station roof requirement bypass, enabled by default. <br> - Changed durability loss prevention options to default on. |
| 1.0.4     | - Added admin-only durability loss prevention options. <br> - Added ConsolePanel Off mode and ordered panel settings. <br> - Reduced config reload noise and made YAML itemset reload safer with other mods. |
| 1.0.3     | - Fixed admin commands not working on dedi. <br> - Fortified how unlearn command works. |
| 1.0.2     | - Fixed custom itemsets not recognizing `All skill`                                     |
| 1.0.1     | - Added Console panel GUI <br> - Refactored some codes                                  |
| 1.0.0     | - Initial Release                                                                       |
