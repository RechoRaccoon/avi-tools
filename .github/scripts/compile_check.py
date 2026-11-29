"""
Compiles the package's editor scripts against Unity's reference assemblies, the way Unity would,
so compile errors show up in CI instead of in the user's project.

usage: compile_check.py <Unity Editor/Data folder> [extra reference dirs...]
"""
import glob
import os
import subprocess
import sys

root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
data = sys.argv[1]
extra = sys.argv[2:]

refs = []
api = os.path.join(data, "UnityReferenceAssemblies", "unity-4.8-api")
if os.path.isdir(api):
    refs += [os.path.join(api, n) for n in ("mscorlib.dll", "System.dll", "System.Core.dll", "System.Xml.dll")]
    refs += glob.glob(os.path.join(api, "Facades", "*.dll"))
refs += glob.glob(os.path.join(data, "Managed", "UnityEngine", "*.dll"))
for d in extra:
    refs += glob.glob(os.path.join(d, "*.dll"))
if not refs:
    sys.exit("No reference assemblies found under " + data)

sources = sorted(glob.glob(os.path.join(root, "Editor", "**", "*.cs"), recursive=True))
csc = os.environ.get("CSC") or next(iter(sorted(glob.glob("/usr/**/sdk/*/Roslyn/bincore/csc.dll", recursive=True))), None)
if not csc:
    sys.exit("csc.dll not found; set CSC")

defines = "UNITY_EDITOR;UNITY_2022_3_OR_NEWER;UNITY_2021_3_OR_NEWER;UNITY_STANDALONE_WIN;ENABLE_MONO;DEBUG;TRACE"
args = ["dotnet", csc, "-nologo", "-noconfig", "-nostdlib+" if os.path.isdir(api) else "-nostdlib-",
        "-target:library", "-langversion:9.0", "-nullable:disable", "-unsafe-", "-optimize+",
        "-warn:4", "-nowarn:0169,0649,1701,1702", "-define:" + defines,
        "-out:" + os.path.join(os.environ.get("RUNNER_TEMP", "/tmp"), "AviTools.Editor.dll")]
args += ["-r:" + r for r in refs]
args += sources
print(f"Compiling {len(sources)} files against {len(refs)} assemblies")
res = subprocess.run(args)
sys.exit(res.returncode)
