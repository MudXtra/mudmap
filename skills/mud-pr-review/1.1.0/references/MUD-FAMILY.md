# Mud family

The repositories this skill's service covers, as the service listed them on 2026-12-09. The service is the newer source: `list_components` with no arguments names the repositories the component tables cover today.

## Component tables and lookups

`component_api` and `list_components` answer for these from each library's latest stable release on NuGet. `find_symbol`, `find_derived`, `find_bases` and `find_usages` answer for them from the default branch.

| Repository | Kind |
|---|---|
| MudBlazor/MudBlazor | library |
| MudXtra/MudX | library |
| CodeBeamOrg/CodeBeam.MudBlazor.Extensions | library |
| fgilde/MudBlazor.Extensions | library |
| fgilde/MudExRichTextEditor | library |
| danheron/Heron.MudCalendar | library |
| 0phois/MudBlazor.StaticInput | library |
| MyNihongo/MudBlazor.Markdown | library |
| MudXtra/LottiePlayer | library |
| CodeBeamOrg/UltimateAuth | library |
| MudBlazor/MudBlazor.Icons | no components |
| MudBlazor/Templates | app, no shipped components |
| MudBlazor/TryMudBlazor | app, no shipped components |

## Lookups only

The four `find_*` tools hold these. The component tables do not.

| Repository | Kind |
|---|---|
| MudBlazor/ThemeManager | app |
| MudXtra/MudXThemeCreator | app |

## Anything else

A repository that is not listed here is not covered, whatever it is built on. For such a repository, check the Mud components its code uses with `component_api`, and search its own tracked files for everything else.
