# metis_looga (METIS 5.2.1 + GKlib 8bd6bad)

`Windows/x86_64/metis_looga.dll` is the METIS graph partitioner that the virtual geometry builder uses for the
cluster and group partitions of quadric builds (`ClusterMetis`, `ClusterPartitioner.PartitionMetis`). It is the same
METIS version and type widths that Unreal Engine 5.8 Nanite uses. Editor only (Windows x64).

## Sources

- METIS 5.2.1: https://github.com/KarypisLab/METIS, tag v5.2.1, archive `METIS-5.2.1.tar.gz`
  (SHA-256 1a4665b2cd07edc2f734e30d7460afb19c1217c2547c2ac7bf6e1848d50aff7a).
  Copyright 1995-2013, Regents of the University of Minnesota. Apache License 2.0 (`METIS-LICENSE.txt`).
- GKlib 8bd6bad: https://github.com/KarypisLab/GKlib, commit 8bd6bad, archive `GKlib-8bd6bad.tar.gz`
  (SHA-256 427956ab0dfbb7e708bfb250a968037014e1bf1b54cea6595098010847a1d291).
  Copyright 1995-2018, Regents of the University of Minnesota. Apache License 2.0 (`GKlib-LICENSE.txt`).

## Changes to the sources

One change, in GKlib `gk_arch.h`: `#include <math.h>` before `#ifndef INFINITY`, so that every unit uses the
C runtime INFINITY. No METIS or GKlib source file uses INFINITY; the change removes a macro redefinition warning.

## Build

Visual Studio (MSVC x64), release, static C runtime. GKlib and METIS compile into separate object folders (both
have a `graph.c`), then link into one DLL:

```
cl /nologo /c /O2 /MT /W1 /D_WINDLL /DWIN32 /DMSC /D_CRT_SECURE_NO_DEPRECATE /DUSE_GKREGEX
   "/D__thread=__declspec(thread)" /DNDEBUG /DNDEBUG2 /DIDXTYPEWIDTH=32 /DREALTYPEWIDTH=32
   /I GKlib-8bd6bad /I METIS-5.2.1/include /I METIS-5.2.1/libmetis  (GKlib *.c to gk\, libmetis *.c to metis\)
link /nologo /DLL /OUT:metis_looga.dll gk\*.obj metis\*.obj
```

`USE_GKRAND` is off: METIS takes its random numbers from the C runtime `rand()`, seeded by each METIS call.
