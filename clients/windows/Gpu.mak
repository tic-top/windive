FLAGS=/nologo /c /std:c++20 /EHsc /O2 /fp:precise /utf-8
CORE=..\..\core
IMPORT=$(TARGET)\release\SkydiveCore.dll.lib
TAIL=third_party\tailremote
TAILHEADERS=$(TAIL)\Encoder.h $(TAIL)\EncoderOutput.h $(TAIL)\EncoderSelection.h $(TAIL)\Desktop.h $(TAIL)\SmallContainers.h

NativeVideo: $(CACHE)\NativeVideo.exe
VideoObjects: $(CACHE)\Video.obj $(CACHE)\TailEncoder.obj $(CACHE)\TailSelection.obj

$(CACHE)\Video.obj: Capture\GpuVideo.cpp Capture\CaptureClock.h Capture\CaptureFeed.h Capture\VideoLoop.h Capture\TailEncoder.h Probes\GpuProbe.cpp $(TAIL)\GraphicsCapture.h $(TAIL)\CapturePolicy.h $(TAILHEADERS) $(CORE)\include\SkydiveCore.h Gpu.mak
	cl $(FLAGS) /I$(CORE)\include /Fo$@ Capture\GpuVideo.cpp

$(CACHE)\Video.obj: Probes\WindowCard.h

$(CACHE)\TailEncoder.obj: $(TAIL)\Encoder.cpp $(TAILHEADERS) Gpu.mak
	cl $(FLAGS) /DNOMINMAX /DTAILREMOTE_UNTAGGED_COLOR /Fo$@ $(TAIL)\Encoder.cpp

$(CACHE)\TailSelection.obj: $(TAIL)\EncoderSelection.cpp $(TAILHEADERS) Gpu.mak
	cl $(FLAGS) /DNOMINMAX /Fo$@ $(TAIL)\EncoderSelection.cpp

$(CACHE)\NativeVideo.exe: $(CACHE)\Video.obj $(CACHE)\TailEncoder.obj $(CACHE)\TailSelection.obj $(IMPORT)
	link /nologo /out:$@ $** wtsapi32.lib
