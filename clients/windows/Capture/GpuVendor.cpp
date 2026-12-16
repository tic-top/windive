#ifdef GPU_PROBE_OPTIMUS
extern "C" __declspec(dllexport) unsigned long NvOptimusEnablement = 1;
extern const bool gpuOptimus = true;
#else
extern const bool gpuOptimus = false;
#endif
