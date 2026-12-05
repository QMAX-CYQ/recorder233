#include "recorder.h"
#include "task.h"
#include "lwrb.h"
#include "calendar.h"
#include "log.h"
#include "data_log.h"
#include "recorder_inter.h"
#include "sdio.h"
#include "led_control.h"
#include "comm_task.h"

volatile recorder_diag_t g_recorder_diag;
static volatile uint8_t recorder_log_ready;

uint8_t RecorderLogIsReady(void)
{
    return recorder_log_ready;
}

#if USE_RECORDER

#define FILE_NAME "Rb"                  // 日志文件前缀
#define OLDEST_FILE_NAME "oldest.txt"   // 记录最早创建文件索引
#define LASTEST_FILE_NAME "lastest.txt" // 记录最新创建文件索引

#define WRITECOUNT_LIMIT 16
#define SD_MOUNT_RETRY_MS 1000U
#define SD_MOUNT_DIAG_DIR "SD_DIAG"
#define SD_HAL_NOT_RUN UINT32_MAX
#define CREATE_SEQ_FILE_NAME "create_seq.txt"
#define RECORDER_FILE_MAGIC 0x52454344UL
#define RECORDER_FILE_VERSION 1UL
#define RECORDER_TEXT_HEADER_SIZE 352U

BYTE pcfile_buffer[PCFILE_BUFFER_SIZE];
BYTE pcfile_write_buffer[PCFILE_WRITE_BUFFER_SIZE];

lwrb_t pcfile_buffer_lwrb;

FIL pcfile_now;
FIL pcfile_lastest;
FIL pcfile_oldest;

BYTE current_filepath[FILE_NAME_MAX_LEN];

pcfile_status_t pcfile_status;
FRESULT isSdCardInit = FR_DISK_ERR; // 初始状态为未挂载
extern Disk_drvTypeDef disk;
extern volatile uint32_t sd_init_ret, sd_init_error;
extern volatile uint32_t sd_wide_ret, sd_wide_error;

static struct
{
    uint32_t failures, tick;
    FRESULT result;
    uint32_t hal_state, hal_error;
    uint32_t init_ret, init_error, wide_ret, wide_error;
    uint32_t card_not_ready;
    uint8_t driver_link_result, disk_initialized;
    file_state_t file_state;
} sd_mount_failure;

static uint32_t g_create_seq = 0;
static uint8_t sd_not_ready_count = 0;
static uint32_t sd_mount_finished_tick;
uint32_t check_write_ok_count = 0;
uint32_t check_write_fail_count = 0;

FRESULT SdCardInit(void)
{
    sd_init_ret = SD_HAL_NOT_RUN;
    sd_init_error = 0U;
    sd_wide_ret = SD_HAL_NOT_RUN;
    sd_wide_error = 0U;
    isSdCardInit = f_mount(&SDFatFS, (TCHAR const *)SDPath, 1); // SD卡挂载
    sd_mount_finished_tick = HAL_GetTick();

    g_recorder_diag.mount_result = (uint32_t)isSdCardInit;
    if (isSdCardInit != FR_OK)
    {
        // 必须在重试覆盖驱动诊断值前保存本次失败现场。
        sd_mount_failure.failures++;
        sd_mount_failure.tick = sd_mount_finished_tick;
        sd_mount_failure.result = isSdCardInit;
        sd_mount_failure.hal_state = (uint32_t)hsd.State;
        sd_mount_failure.hal_error = hsd.ErrorCode;
        sd_mount_failure.init_ret = sd_init_ret;
        sd_mount_failure.init_error = sd_init_error;
        sd_mount_failure.wide_ret = sd_wide_ret;
        sd_mount_failure.wide_error = sd_wide_error;
        sd_mount_failure.card_not_ready = g_recorder_diag.card_not_ready;
        sd_mount_failure.driver_link_result = retSD;
        sd_mount_failure.disk_initialized = disk.is_initialized[SDFatFS.drv];
        sd_mount_failure.file_state = pcfile_status.state;
    }
    return isSdCardInit;
}

static uint8_t IsSdCardExist(void)
{
    if (BSP_SD_GetCardState() == SD_TRANSFER_OK)
    {
        sd_not_ready_count = 0;
        return 1;
    }

    g_recorder_diag.card_not_ready++;
    if (++sd_not_ready_count >= 3)
    {
        recorder_log_ready = 0U;
        f_close(&pcfile_now);
        memset(&pcfile_now, 0, sizeof(pcfile_now));
    }

    return 0;
}

uint32_t start_time;
uint32_t end_time;
uint32_t cost_time;
uint32_t max_time;
uint32_t total_time;
float total_Mb;
float averange_time;
float averange_speed;
uint32_t averange_cnt;
extern uint8_t log_flag;
uint32_t max_lwrb_size;
// 同步缓存到文件
static void SyncToFile(void)
{
    UINT write_number = 0;
    FIL *temp = &pcfile_now;
    size_t used_size;
    uint8_t wrote = 0;
    FRESULT check_res = FR_DISK_ERR;
    FRESULT check_sync_res = FR_DISK_ERR;
    uint32_t current_write_size = 0;
    uint32_t diagnostic_start;
    uint32_t diagnostic_elapsed;

    start_time = HAL_GetTick();
	uint32_t wait_time = start_time + 1000;//最多写1s
	uint32_t systick = start_time;
    do
    {
		systick = HAL_GetTick();
        used_size = lwrb_get_full(&pcfile_buffer_lwrb);
		max_lwrb_size = (used_size > max_lwrb_size ? used_size : max_lwrb_size);
        if (used_size >= PCFILE_WRITE_BUFFER_SIZE)
        {
            lwrb_read(&pcfile_buffer_lwrb, pcfile_write_buffer, PCFILE_WRITE_BUFFER_SIZE);
#if COMM_INTERFACE == COMM_INTERFACE_USB
            comm_task_notify();
#endif

            g_recorder_diag.dequeued_bytes += PCFILE_WRITE_BUFFER_SIZE;
            g_recorder_diag.write_attempts++;
            diagnostic_start = HAL_GetTick();
            g_recorder_diag.last_write_tick = diagnostic_start;
            g_recorder_diag.write_active = 1U;
            check_res = f_write(temp, pcfile_write_buffer, PCFILE_WRITE_BUFFER_SIZE, &write_number);
            g_recorder_diag.write_active = 0U;
            diagnostic_elapsed = HAL_GetTick() - diagnostic_start;
            g_recorder_diag.last_write_ms = diagnostic_elapsed;
            if (diagnostic_elapsed > g_recorder_diag.max_write_ms)
                g_recorder_diag.max_write_ms = diagnostic_elapsed;
            g_recorder_diag.last_write_result = (uint32_t)check_res;
            g_recorder_diag.last_write_bytes = write_number;
            g_recorder_diag.write_reported_bytes += write_number;
            if (check_res != FR_OK) g_recorder_diag.write_error++;
            if (write_number != PCFILE_WRITE_BUFFER_SIZE) g_recorder_diag.write_short++;
            if (write_number < PCFILE_WRITE_BUFFER_SIZE)
                g_recorder_diag.unconfirmed_bytes += PCFILE_WRITE_BUFFER_SIZE - write_number;
            if ((check_res != FR_OK) || (write_number != PCFILE_WRITE_BUFFER_SIZE))
                g_recorder_diag.last_write_error_tick = HAL_GetTick();
            if ((check_res != FR_OK) || (write_number != PCFILE_WRITE_BUFFER_SIZE))
            {
                check_write_fail_count++;
                break;
            }
            current_write_size += write_number;
            wrote = 1;
        }
        else
        {
            break;
        }
    }while (systick < wait_time);

    if (wrote)
    {
        g_recorder_diag.sync_attempts++;
        diagnostic_start = HAL_GetTick();
        g_recorder_diag.last_sync_tick = diagnostic_start;
        check_sync_res = f_sync(temp);
        diagnostic_elapsed = HAL_GetTick() - diagnostic_start;
        if (diagnostic_elapsed > g_recorder_diag.max_sync_ms)
            g_recorder_diag.max_sync_ms = diagnostic_elapsed;
        g_recorder_diag.last_sync_result = (uint32_t)check_sync_res;
        if (check_sync_res != FR_OK) g_recorder_diag.sync_error++;
        if (check_sync_res == FR_OK)
        {
            check_write_ok_count++;
        }
        else
        {
            check_write_fail_count++;
        }
        end_time = HAL_GetTick();
        cost_time = end_time - start_time;
        max_time = (cost_time > max_time ? cost_time : max_time);
        total_time += cost_time;
        averange_cnt++;
        averange_time = (float)total_time / averange_cnt;
        total_Mb += (float)current_write_size / MB;
        averange_speed = (float)total_Mb / total_time * 1000; // MB/S
    }
}

static uint8_t IsRecorderName(const char *file_name, uint32_t *index)
{
    unsigned int tmp;
    char tail;

    if (file_name == NULL || index == NULL)
        return 0;

    if (sscanf(file_name, "Rb%u.txt%c", &tmp, &tail) == 1)
    {
        if (tmp < FILE_MAX_NUM)
        {
            *index = (uint32_t)tmp;
            return 1;
        }
    }
    return 0;
}

static uint8_t IndexToFileName(uint32_t index, BYTE *file_name)
{
    if (index <= FILE_MAX_NUM && file_name != NULL)
    {
        snprintf((char *)file_name, FILE_NAME_MAX_LEN, "%s%u.txt", FILE_NAME, (unsigned int)index);
        return 1;
    }

    return 0;
}

static uint8_t FileNameToIndex(BYTE *file_name, uint32_t *index)
{
    unsigned int tmp;
    char tail;

    if (file_name != NULL && index != NULL)
    {
        if (sscanf((char *)file_name, "Rb%u.txt%c", &tmp, &tail) == 1)
        {
            if (tmp < FILE_MAX_NUM)
            {
                *index = (uint32_t)tmp;
                return 1;
            }
        }
    }
    return 0;
}

/* 每次重建短文本文件，避免新内容较短时留下旧尾巴。
 * 不写字符串末尾的 NUL，检查短写和关闭同步的返回值。 */
static FRESULT WriteTextFile(const char *path, const char *text, BYTE create_mode)
{
    FIL fp;
    UINT written = 0U;
    UINT length;
    FRESULT result, close_result;
    if (path == NULL || text == NULL) return FR_INVALID_PARAMETER;
    length = (UINT)strlen(text);
    result = f_open(&fp, (const TCHAR *)path, create_mode | FA_WRITE);
    if (result != FR_OK) return result;
    result = f_write(&fp, text, length, &written);
    if (result == FR_OK && written != length) result = FR_DISK_ERR;
    close_result = f_close(&fp);
    return result == FR_OK ? close_result : result;
}

static FRESULT WriteMetadataText(const char *path, const char *text)
{
    return WriteTextFile(path, text, FA_CREATE_ALWAYS);
}

static FRESULT SaveSdMountFailure(void)
{
    char text[512];
    char path[sizeof(SD_MOUNT_DIAG_DIR "/MOUNT4294967295.TXT")];
    FRESULT result;
    int length = snprintf(text, sizeof(text),
        "SD mount recovery\r\n"
        "failure_count=%lu\r\nlast_failure_tick_ms=%lu\r\nrecovery_tick_ms=%lu\r\n"
        "mount_result=%u\r\nhsd.State=%lu\r\nhsd.ErrorCode=0x%08lX\r\n"
        "sd_init_ret=0x%08lX\r\nsd_init_error=0x%08lX\r\n"
        "sd_wide_ret=0x%08lX\r\nsd_wide_error=0x%08lX\r\n"
        "card_not_ready=%lu\r\nretSD=%u\r\ndisk_initialized=%u\r\npcfile_status.state=%u\r\n"
        "HAL return 0xFFFFFFFF = not called\r\n"
        "End of report\r\n",
        (unsigned long)sd_mount_failure.failures, (unsigned long)sd_mount_failure.tick,
        (unsigned long)sd_mount_finished_tick, (unsigned int)sd_mount_failure.result,
        (unsigned long)sd_mount_failure.hal_state, (unsigned long)sd_mount_failure.hal_error,
        (unsigned long)sd_mount_failure.init_ret, (unsigned long)sd_mount_failure.init_error,
        (unsigned long)sd_mount_failure.wide_ret, (unsigned long)sd_mount_failure.wide_error,
        (unsigned long)sd_mount_failure.card_not_ready, (unsigned int)sd_mount_failure.driver_link_result,
        (unsigned int)sd_mount_failure.disk_initialized, (unsigned int)sd_mount_failure.file_state);
    if (length < 0 || (size_t)length >= sizeof(text)) return FR_INT_ERR;

    result = f_mkdir(SD_MOUNT_DIAG_DIR);
    if (result != FR_OK && result != FR_EXIST) return result;
    // 每次创建新报告，保留以前的报告和可能中断的现场。
    for (uint32_t index = 1U; index != 0U; index++)
    {
        snprintf(path, sizeof(path), SD_MOUNT_DIAG_DIR "/MOUNT%lu.TXT", (unsigned long)index);
        result = WriteTextFile(path, text, FA_CREATE_NEW);
        if (result != FR_EXIST) return result;
    }
    return FR_DENIED;
}

/* 为结束符保留一字节，并兼容旧版 NUL 结尾及新版 CRLF 文本。 */
static uint8_t ReadMetadataText(const char *path, char *text, UINT capacity)
{
    FIL fp;
    UINT read_bytes = 0U;
    size_t length;
    FRESULT result, close_result;
    if (path == NULL || text == NULL || capacity < 2U) return 0U;
    result = f_open(&fp, (const TCHAR *)path, FA_OPEN_EXISTING | FA_READ);
    if (result != FR_OK) return 0U;
    result = f_read(&fp, text, capacity - 1U, &read_bytes);
    close_result = f_close(&fp);
    if (result != FR_OK || close_result != FR_OK || read_bytes == 0U) return 0U;
    text[read_bytes] = '\0';
    length = strlen(text);
    while (length != 0U && (text[length - 1U] == '\r' || text[length - 1U] == '\n' ||
                           text[length - 1U] == ' ' || text[length - 1U] == '\t'))
        text[--length] = '\0';
    return length != 0U;
}

static uint8_t LoadCreateSeq(uint32_t *seq)
{
    char buf[32] = {0};
    uint32_t value = 0U;
    size_t i;

    if (seq == NULL)
    {
        return 0;
    }

    if (!ReadMetadataText(CREATE_SEQ_FILE_NAME, buf, sizeof(buf))) return 0U;
    /* 只接受十进制数字，拒绝负数、尾部垃圾和 uint32 溢出。 */
    for (i = 0U; buf[i] != '\0'; i++) {
        uint32_t digit;
        if (buf[i] < '0' || buf[i] > '9') return 0U;
        digit = (uint32_t)(buf[i] - '0');
        if (value > (UINT32_MAX - digit) / 10U) return 0U;
        value = value * 10U + digit;
    }
    *seq = value;
    return 1;
}

static uint8_t SaveCreateSeq(uint32_t seq)
{
    char text[32];
    int length = snprintf(text, sizeof(text), "%lu\r\n", (unsigned long)seq);
    if (length < 0 || length >= (int)sizeof(text)) return 0U;
    return WriteMetadataText(CREATE_SEQ_FILE_NAME, text) == FR_OK;
}

static uint8_t ReadRecorderFileHeader(const char *file_name, recorder_file_header_t *header)
{
    FRESULT res;
    FIL fp;
    UINT br;
    char text_header[RECORDER_TEXT_HEADER_SIZE + 1U];
    char *line_end;
    char extra;
    unsigned int version;
    unsigned int index;
    unsigned long magic_value;
    unsigned long create_seq;

    if ((file_name == NULL) || (header == NULL))
    {
        return 0;
    }

    res = f_open(&fp, (const TCHAR *)file_name, FA_OPEN_EXISTING | FA_READ);
    if (res != FR_OK)
    {
        return 0;
    }

    /* Keep existing binary recorder files readable. */
    res = f_read(&fp, header, sizeof(*header), &br);
    if ((res == FR_OK) &&
        (br == sizeof(*header)) &&
        (header->magic == RECORDER_FILE_MAGIC) &&
        (header->version == RECORDER_FILE_VERSION) &&
        (header->index < FILE_MAX_NUM))
    {
        f_close(&fp);
        return 1;
    }

    res = f_lseek(&fp, 0);
    if (res != FR_OK)
    {
        f_close(&fp);
        return 0;
    }

    res = f_read(&fp, text_header, RECORDER_TEXT_HEADER_SIZE, &br);
    f_close(&fp);
    if (res != FR_OK)
    {
        return 0;
    }
    text_header[br] = '\0';

    if ((br == RECORDER_TEXT_HEADER_SIZE) &&
        (sscanf(text_header,
                "+%*[^\r]\r\n"
                "| MAGIC   : 0x%lx%*[^\r]\r\n"
                "| VERSION : %u%*[^\r]\r\n"
                "| INDEX   : %u%*[^\r]\r\n"
                "| SEQ     : %lu%*[^\r]\r\n"
                "| AUTHOR  : CYQ,LJY%*[^\r]\r\n"
                "+%*[^\r]\r\n"
                "\r\n",
                &magic_value, &version, &index, &create_seq) == 4) &&
        (magic_value == RECORDER_FILE_MAGIC) &&
        (version == RECORDER_FILE_VERSION) &&
        (index < FILE_MAX_NUM))
    {
        header->magic = RECORDER_FILE_MAGIC;
        header->version = version;
        header->index = index;
        header->create_seq = (uint32_t)create_seq;
        return 1;
    }

    if ((sscanf(text_header,
                "+%*[^\r]\r\n"
                "| MAGIC   : 0x%lx%*[^\r]\r\n"
                "| VERSION : %u%*[^\r]\r\n"
                "| INDEX   : %u%*[^\r]\r\n"
                "| SEQ     : %lu%*[^\r]\r\n"
                "+%*[^\r]\r\n"
                "\r\n",
                &magic_value, &version, &index, &create_seq) == 4) &&
        (magic_value == RECORDER_FILE_MAGIC) &&
        (version == RECORDER_FILE_VERSION) &&
        (index < FILE_MAX_NUM))
    {
        header->magic = RECORDER_FILE_MAGIC;
        header->version = version;
        header->index = index;
        header->create_seq = (uint32_t)create_seq;
        return 1;
    }

    line_end = strchr(text_header, '\n');
    if (line_end == NULL)
    {
        return 0;
    }
    if ((line_end > text_header) && (*(line_end - 1) == '\r'))
    {
        line_end--;
    }
    *line_end = '\0';

    if ((sscanf(text_header, "magic=0x%lx,version=%u,index=%u,seq=%lu%c",
                &magic_value, &version, &index, &create_seq, &extra) != 4) ||
        (magic_value != RECORDER_FILE_MAGIC) ||
        (version != RECORDER_FILE_VERSION) ||
        (index >= FILE_MAX_NUM))
    {
        return 0;
    }

    header->magic = RECORDER_FILE_MAGIC;
    header->version = version;
    header->index = index;
    header->create_seq = (uint32_t)create_seq;

    return 1;
}

static uint8_t WriteRecorderFileHeader(FIL *fp, uint32_t index)
{
    FRESULT res;
    UINT bw;
    int len;
    char border[49];
    char magic_text[32];
    char version_text[32];
    char index_text[32];
    char seq_text[32];
    char author_text[] = "AUTHOR  : CYQ,LJY";
    char text_header[RECORDER_TEXT_HEADER_SIZE + 1U];

    if ((fp == NULL) || (index >= FILE_MAX_NUM))
    {
        return 0;
    }

    g_create_seq++;

    border[0] = '+';
    memset(&border[1], '-', 46U);
    border[47] = '+';
    border[48] = '\0';

    snprintf(magic_text, sizeof(magic_text), "MAGIC   : 0x%08lX",
             (unsigned long)RECORDER_FILE_MAGIC);
    snprintf(version_text, sizeof(version_text), "VERSION : %010lu",
             (unsigned long)RECORDER_FILE_VERSION);
    snprintf(index_text, sizeof(index_text), "INDEX   : %010lu",
             (unsigned long)index);
    snprintf(seq_text, sizeof(seq_text), "SEQ     : %010lu",
             (unsigned long)g_create_seq);

    len = snprintf(text_header, sizeof(text_header),
                   "%s\r\n"
                   "| %-44s |\r\n"
                   "| %-44s |\r\n"
                   "| %-44s |\r\n"
                   "| %-44s |\r\n"
                   "| %-44s |\r\n"
                   "%s\r\n"
                   "\r\n",
                   border, magic_text, version_text, index_text, seq_text, author_text, border);
    if ((len != RECORDER_TEXT_HEADER_SIZE) || ((len & 0x03) != 0))
    {
        g_create_seq--;
        return 0;
    }

    res = f_write(fp, text_header, (UINT)len, &bw);
    if ((res != FR_OK) || (bw != (UINT)len))
    {
        g_create_seq--;
        return 0;
    }

    if (!SaveCreateSeq(g_create_seq))
    {
        g_create_seq--;
        return 0;
    }

    return 1;
}

// 判断日志文件是否存在
static uint8_t IsFileExist(uint32_t index)
{
    BYTE file_name[FILE_NAME_MAX_LEN];
    FILINFO fno;

    IndexToFileName(index, file_name);

    if (f_stat((const TCHAR *)file_name, &fno) == FR_OK)
    {
        return 1;
    }
    log_printf("file not exist!\r\n");
    return 0;
}

static uint8_t ReadIndexFromFile(const char *meta_file, uint32_t *index)
{
    BYTE file_name[FILE_NAME_MAX_LEN] = {0};

    if ((meta_file == NULL) || (index == NULL))
    {
        return 0;
    }

    if (!ReadMetadataText(meta_file, (char *)file_name, sizeof(file_name))) return 0U;
    return FileNameToIndex(file_name, index);
}

static uint8_t FileIndexUpdate(void)
{
    uint32_t current_index;
    uint32_t oldest_index;

    if (!ReadIndexFromFile(LASTEST_FILE_NAME, &current_index))
    {
        return 0;
    }

    if (!ReadIndexFromFile(OLDEST_FILE_NAME, &oldest_index))
    {
        return 0;
    }

    if (current_index >= FILE_MAX_NUM || oldest_index >= FILE_MAX_NUM)
    {
        return 0;
    }

    pcfile_status.current_index = current_index;
    pcfile_status.oldest_index = oldest_index;

    return 1;
}

static uint8_t DeleteFile(uint32_t index)
{
    BYTE file_name[FILE_NAME_MAX_LEN];
    FRESULT res = FR_DISK_ERR;

    IndexToFileName(index, file_name);

    res = f_unlink((const TCHAR *)file_name);
    if (res != FR_OK)
    {
        DEBUG_INFO("delete file failed!\r\n");
        return 0;
    }

    return 1;
}

// 保存最早的索引
static FRESULT SaveOldestIndex(void)
{
    char text[FILE_NAME_MAX_LEN];
    int length;
    if (pcfile_status.oldest_index >= FILE_MAX_NUM) return FR_INVALID_PARAMETER;
    length = snprintf(text, sizeof(text), "Rb%lu.txt\r\n", (unsigned long)pcfile_status.oldest_index);
    if (length < 0 || length >= (int)sizeof(text)) return FR_INVALID_PARAMETER;
    return WriteMetadataText(OLDEST_FILE_NAME, text);
}

// 保存最新的索引
static FRESULT SaveLastestIndex(void)
{
    char text[FILE_NAME_MAX_LEN];
    int length;
    if (pcfile_status.current_index >= FILE_MAX_NUM) return FR_INVALID_PARAMETER;
    length = snprintf(text, sizeof(text), "Rb%lu.txt\r\n", (unsigned long)pcfile_status.current_index);
    if (length < 0 || length >= (int)sizeof(text)) return FR_INVALID_PARAMETER;
    return WriteMetadataText(LASTEST_FILE_NAME, text);
}

// 创建新文件
static void CreateNewFile(void)
{
    FRESULT res = FR_DISK_ERR;
    uint32_t next_index;
    FIL new_file;
    BYTE file_name[FILE_NAME_MAX_LEN] = {0};

    next_index = (pcfile_status.current_index + 1U) % FILE_MAX_NUM;
    IndexToFileName(next_index, file_name);

    if (pcfile_status.state != RS_INIT)
    {
        res = f_close(&pcfile_now);
        if (res != FR_OK)
        {
            return;
        }
    }

    /* 创建完成前不发布写卡就绪。 */
    recorder_log_ready = 0U;
    // 新建当前文件
    res = f_open(&pcfile_now, (const TCHAR *)file_name, FA_CREATE_ALWAYS | FA_WRITE | FA_READ);
    if (res != FR_OK)
    {
        return;
    }

    if (!WriteRecorderFileHeader(&pcfile_now, next_index))
    {
        f_close(&pcfile_now);
        return;
    }

    /* 文件头落盘成功后才允许主板开始生成日志。 */
    if (f_sync(&pcfile_now) != FR_OK) {
        f_close(&pcfile_now);
        return;
    }
    recorder_log_ready = 1U;
#if COMM_INTERFACE == COMM_INTERFACE_USB
    comm_task_notify();
#endif
    pcfile_status.current_index = next_index;
    strcpy((char *)current_filepath, (char *)file_name);
    log_printf("new file created:%s\r\n", file_name);
    SaveLastestIndex();
}

// 检查文件大小
static void FileSizeCheck(void)
{
    FIL *temp = &pcfile_now;

    if (f_size(temp) >= PCFILE_SIZE)
    {
        CreateNewFile();
    }
}

DWORD free_size = 0;
// 检查剩余空间
static void RemainingSpaceCheck(void)
{
    FATFS *pfs = &SDFatFS;
    DWORD free_clust;

    uint32_t res = f_getfree(SDPath, &free_clust, &pfs);
    if (res == FR_OK)
    {
        free_size = free_clust * pfs->csize / 2; // 单位是kbyte
        if (free_size <= FREE_SIZE_LIMIT)
        {
            DeleteFile(pcfile_status.oldest_index); // 删除最早创建的文件
            pcfile_status.oldest_index = (pcfile_status.oldest_index + 1U) % FILE_MAX_NUM;
            SaveOldestIndex();
        }
    }
    else
    {
        return;
    }
}

static uint8_t NeedRebuildFileIndex(void)
{
    if (!IsFileExist(pcfile_status.oldest_index))
    {
        return 1;
    }

    if (!IsFileExist(pcfile_status.current_index))
    {
        return 1;
    }

    return 0;
}

static uint8_t RebuildFileIndexByHeader(void)
{
    FRESULT res;
    DIR dir;
    FILINFO fno;
    uint8_t found = 0;
    uint32_t oldest_index = 0;
    uint32_t lastest_index = 0;
    uint64_t min_seq = 0;
    uint64_t max_seq = 0;
    recorder_file_header_t header;

    res = f_opendir(&dir, "/");
    if (res != FR_OK)
    {
        return 0;
    }

    while (1)
    {
        res = f_readdir(&dir, &fno);
        if ((res != FR_OK) || (fno.fname[0] == 0))
        {
            break;
        }

        if (fno.fattrib & AM_DIR)
        {
            continue;
        }

        if (!IsRecorderName((char *)fno.fname, &header.index))
        {
            continue;
        }

        if (!ReadRecorderFileHeader((char *)fno.fname, &header))
        {
            continue;
        }

        if (!found)
        {
            found = 1;
            min_seq = header.create_seq;
            max_seq = header.create_seq;
            oldest_index = header.index;
            lastest_index = header.index;
        }
        else
        {
            if (header.create_seq < min_seq)
            {
                min_seq = header.create_seq;
                oldest_index = header.index;
            }

            if (header.create_seq > max_seq)
            {
                max_seq = header.create_seq;
                lastest_index = header.index;
            }
        }
    }

    f_closedir(&dir);

    if (!found)
    {
        return 0;
    }

    pcfile_status.oldest_index = oldest_index;
    pcfile_status.current_index = lastest_index;
    g_create_seq = max_seq;
    SaveCreateSeq(g_create_seq);

    return 1;
}

static void RecorderCreateFileOnBoot(void)
{
    uint8_t recovered = 0;

    if (FileIndexUpdate())
    {
        recovered = 1;
        if (NeedRebuildFileIndex())
        {
            if (RebuildFileIndexByHeader())
            {
                SaveOldestIndex();
                SaveLastestIndex();
            }
            else
            {
                recovered = 0;
                pcfile_status.current_index = FILE_MAX_NUM - 1;
                pcfile_status.oldest_index = 0;
                g_create_seq = 0;
                SaveCreateSeq(g_create_seq);
            }
        }
    }
    else
    {
        if (RebuildFileIndexByHeader())
        {
            recovered = 1;
            SaveOldestIndex();
            SaveLastestIndex();
        }
        else
        {
            recovered = 0;
            pcfile_status.current_index = FILE_MAX_NUM - 1;
            pcfile_status.oldest_index = 0;
            g_create_seq = 0;
            SaveCreateSeq(g_create_seq);
        }
    }

    if (recovered && (g_create_seq == 0) && (!LoadCreateSeq(&g_create_seq)))
    {
        RebuildFileIndexByHeader();
    }

    CreateNewFile();

    if (!recovered)
    {
        pcfile_status.oldest_index = pcfile_status.current_index;
    }

    SaveOldestIndex();
    SaveLastestIndex();
}

void RecorderStateUpdate(void)
{
    if (isSdCardInit != FR_OK &&
        HAL_GetTick() - sd_mount_finished_tick >= SD_MOUNT_RETRY_MS)
    {
        // 卷挂载失败时，底层驱动仍可能已缓存初始化成功。
        disk.is_initialized[SDFatFS.drv] = 0U;
        SdCardInit();
    }
    if (isSdCardInit != FR_OK) {
        SD_led_control(isSdCardInit, pcfile_status.state);
        return;
    }
    if (!IsSdCardExist()) {
        SD_led_control(FR_NOT_READY, pcfile_status.state);
        return;
    }
    SD_led_control(FR_OK, pcfile_status.state);
    static uint8_t cnt = 0;

    switch (pcfile_status.state)
    {
    case RS_INIT:
    {
        if (sd_mount_failure.failures != 0U)
        {
            FRESULT result = SaveSdMountFailure();
            if (result != FR_OK)
            {
                log_printf("[sd-mount] diagnostic save failed: %u\r\n", (unsigned int)result);
                // 关闭失败可能残留 FatFs 文件锁，下次重挂载再写报告。
                isSdCardInit = FR_NOT_READY;
                sd_mount_finished_tick = HAL_GetTick();
                break;
            }
            sd_mount_failure.failures = 0U;
        }
        RecorderCreateFileOnBoot();
        pcfile_status.state = recorder_log_ready ? RS_READY : RS_INIT;
        break;
    }

    case RS_CLOSE:
    {

        break;
    }

    case RS_READY:
    {
        cnt++;
        if (cnt % 10 == 0)
        {
            RemainingSpaceCheck();
            FileSizeCheck();
            cnt = 0;
        }
        SyncToFile();

        break;
    }
        /* code */

    default:
        break;
    }
}

void RecorderData(const char *buf, size_t len)
{
    (void)RecorderDataWrite(buf, len);
}

uint8_t RecorderDataWrite(const char *buf, size_t len)
{
    uint8_t written;

    if ((buf == NULL) || (len == 0U))
    {
        return 0U;
    }

    taskENTER_CRITICAL();
    g_recorder_diag.ring_attempts++;
    written = lwrb_write_ex(&pcfile_buffer_lwrb, buf, (lwrb_sz_t)len, NULL, LWRB_FLAG_WRITE_ALL);
    if (written) g_recorder_diag.ring_accepted_bytes += (uint32_t)len;
    else {
        g_recorder_diag.ring_rejected++;
        g_recorder_diag.ring_rejected_bytes += (uint32_t)len;
    }
    taskEXIT_CRITICAL();
    return written;
}

uint8_t RecorderDataGetBufferStatus(size_t *free_size)
{
    uint8_t ready;

    taskENTER_CRITICAL();
    ready = lwrb_is_ready(&pcfile_buffer_lwrb);
    if (free_size != NULL)
    {
        *free_size = (size_t)lwrb_get_free(&pcfile_buffer_lwrb);
    }
    taskEXIT_CRITICAL();
    return ready;
}

void RecorderInit(void)
{
    recorder_log_ready = 0U;
    lwrb_init(&pcfile_buffer_lwrb, pcfile_buffer, PCFILE_BUFFER_SIZE);
    SdCardInit();
    pcfile_status.state = RS_INIT;
}

#else
void RecorderInit(void)
{
    return;
}

void RecorderData(const char *buf, size_t len)
{
    UNUSED(buf);
    UNUSED(len);
}

#endif
