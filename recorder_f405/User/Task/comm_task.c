#include "comm_task.h"
#include "comm.h"
#include "cmsis_os.h"

#if COMM_INTERFACE == COMM_INTERFACE_USB
#include "FreeRTOS.h"
#include "task.h"

#define COMM_USB_MAINTENANCE_MS 10U
static TaskHandle_t volatile comm_task_handle;

void comm_task_notify(void)
{
    TaskHandle_t task = comm_task_handle;
    if (task != NULL) (void)xTaskNotifyGive(task);
}
#endif

void comm_task(void const *argument)
{
    (void)argument;

#if COMM_INTERFACE == COMM_INTERFACE_USB
    comm_task_handle = (TaskHandle_t)osThreadGetId();
    for (;;) {
        comm_poll();
        /* Timeouts and retries still need service when no USB event arrives. */
        (void)ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(COMM_USB_MAINTENANCE_MS));
    }
#else
    for (;;) {
        uint32_t wake_time = osKernelSysTick();
        comm_poll();
        osDelayUntil(&wake_time, 1U);
    }
#endif
}
