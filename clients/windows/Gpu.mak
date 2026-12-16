FLAGS=/nologo /c /std:c++20 /EHsc /O2 /fp:precise /utf-8
CORE=..\..\core
IMPORT=$(TARGET)\x86_64-pc-windows-msvc\release\SkydiveCore.dll.lib

NativeVideo: $(CACHE)\NativeVideoAMD.exe $(CACHE)\NativeVideoNVIDIA.exe
VideoObjects: $(CACHE)\Video.obj $(CACHE)\AMD.obj $(CACHE)\NVIDIA.obj
GpuProbe: $(CACHE)\GpuProbeAMD.exe $(CACHE)\GpuProbeNVIDIA.exe

$(CACHE)\Video.obj: Capture\GpuVideo.cpp Probes\GpuProbe.cpp $(CORE)\include\SkydiveCore.h Gpu.mak
	cl $(FLAGS) /I$(CORE)\include /Fo$@ Capture\GpuVideo.cpp

$(CACHE)\Probe.obj: Probes\GpuProbe.cpp Gpu.mak
	cl $(FLAGS) /Fo$@ Probes\GpuProbe.cpp

$(CACHE)\AMD.obj: Capture\GpuVendor.cpp Gpu.mak
	cl $(FLAGS) /Fo$@ Capture\GpuVendor.cpp

$(CACHE)\NVIDIA.obj: Capture\GpuVendor.cpp Gpu.mak
	cl $(FLAGS) /DGPU_PROBE_OPTIMUS /Fo$@ Capture\GpuVendor.cpp

$(CACHE)\NativeVideoAMD.exe: $(CACHE)\Video.obj $(CACHE)\AMD.obj $(IMPORT)
	link /nologo /out:$@ $**

$(CACHE)\NativeVideoNVIDIA.exe: $(CACHE)\Video.obj $(CACHE)\NVIDIA.obj $(IMPORT)
	link /nologo /out:$@ $**

$(CACHE)\GpuProbeAMD.exe: $(CACHE)\Probe.obj $(CACHE)\AMD.obj
	link /nologo /out:$@ $**

$(CACHE)\GpuProbeNVIDIA.exe: $(CACHE)\Probe.obj $(CACHE)\NVIDIA.obj
	link /nologo /out:$@ $**
