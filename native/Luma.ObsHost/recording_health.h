#pragma once

#include "obs_session.h"

#include <obs.h>

// Called under the session lock. Tear down meters before releasing their sources.
void BeginHealthMonitoring(bool video, obs_source_t* system, obs_source_t* mic);
void PauseHealthMonitoring(SessionStatus& status, bool pause);
void EndHealthMonitoring(SessionStatus& status);
void UpdateRecordingHealth(SessionStatus& status, int fps);
void UpdateAudioHealth(SessionStatus& status);
