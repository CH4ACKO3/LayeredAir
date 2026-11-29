import argparse
from pathlib import Path
from xml.etree import ElementTree
from zipfile import ZIP_DEFLATED, ZipFile

ROOT = Path(__file__).resolve().parents[1]
PACKAGES = {
    "layers": ("CH4AcKO3_LayeredAir", ROOT,
               ["About", "LoadFolders.xml", "Languages", "Shared", "Strata/Defs",
                "Strata/Languages", "Strata/Source", "AASB/Source"],
               [("Strata", "Strata/", "CH4AcKO3.StrataAOPrototype.dll"),
                ("AASB", "AASB/", "CH4AcKO3.AasbAO.dll")]),
    "fixes": ("CH4AcKO3_AtmosphereFixes", ROOT / "AOFixes",
              ["About", "LoadFolders.xml", "Patches", "Source", "ThirdPartyLicenses",
               "Libraries/Assemblies/CSparse.dll"],
              [("AOFixes", "", "CH4AcKO3.AtmosphereFixes.dll")]),
}


def package(spec, output, assemblies, install):
    name, source, inputs, modules = spec
    files = {}
    for item in inputs:
        path = source / item
        entries = path.rglob("*") if path.is_dir() else [path]
        for entry in entries:
            relative = entry.relative_to(source)
            if not {"obj", "bin"}.intersection(relative.parts) and not entry.is_dir():
                files[relative.as_posix()] = entry
    for module, prefix, dll in modules:
        relative = prefix + "1.7/Assemblies/" + dll
        files[relative] = assemblies / module / dll if assemblies else source / relative

    archive = output / (name + ".zip")
    staged = archive.with_suffix(".zip.tmp")
    with ZipFile(staged, "w", ZIP_DEFLATED) as stream:
        for relative, path in sorted(files.items()):
            data = path.read_bytes()
            if path.suffix == ".xml":
                ElementTree.fromstring(data)
            stream.writestr(name + "/" + relative, data)
            if install:
                target = install / name / relative
                if not target.is_file() or target.read_bytes() != data:
                    target.parent.mkdir(parents=True, exist_ok=True)
                    temp = target.with_suffix(target.suffix + ".tmp")
                    temp.write_bytes(data)
                    temp.replace(target)
    with ZipFile(staged) as stream:
        if stream.testzip():
            raise ValueError("Invalid archive: " + str(staged))
    staged.replace(archive)
    print(f"{archive.name} ({len(files)} files)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--only", choices=PACKAGES)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--assemblies", type=Path)
    parser.add_argument("--install", type=Path)
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    for key in ([args.only] if args.only else PACKAGES):
        package(PACKAGES[key], args.output, args.assemblies, args.install)
