#pragma once

#include "obs_session.h"

inline constexpr char M4aOutputId[] = "luma_m4a";
bool IsAudioFile(const StartRequest& request);
void RegisterM4aOutput();
void PauseM4a(bool paused);
double M4aDuration();
