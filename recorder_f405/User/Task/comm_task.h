#ifndef COMM_TASK_H
#define COMM_TASK_H

#include "control_def.h"

void comm_task(void const *argument);

#if COMM_INTERFACE == COMM_INTERFACE_USB
/* Called from the USB Host or recorder task after publishing new state. */
void comm_task_notify(void);
#endif

#endif
