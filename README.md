# Atmosphere Overhaul — Layered Air

RimWorld 1.7 compatibility for Atmosphere Overhaul with either Strata or As Above, So Below II. Layered Air loads the backend for the active floor mod and carries pressure, heat, moisture, oxygen and trace gases between connected floors.

## Packages

- **CH4AcKO3_LayeredAir** adds cross-floor air simulation. Install Atmosphere Overhaul, Harmony and one supported floor mod.
- **CH4AcKO3_AtmosphereFixes** contains standalone fixes for Atmosphere Overhaul. It can also be used on single-level maps.

Download the `workshop-packages` artifact from a successful [build](https://github.com/CH4ACKO3/LayeredAir/actions/workflows/ci.yml). Extract the mod folders from the individual ZIPs into RimWorld's `Mods` directory.

CI builds all three assemblies from source using the .NET 10 SDK, RimWorld 1.7.5021 reference assemblies and the current Workshop versions of the three upstream mods.
