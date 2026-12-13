#ifndef CS2_SOCIETY_H
#define CS2_SOCIETY_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct Cs2SocietyAbiVersion {
    uint16_t major;
    uint16_t minor;
} Cs2SocietyAbiVersion;

typedef struct Cs2SocietyStats {
    uint64_t tick;
    uint64_t day;
    uint32_t citizen_count;
    uint32_t living_citizen_count;
    uint32_t homeless_citizen_count;
    uint32_t working_citizen_count;
    uint32_t household_count;
    int64_t total_money_cents;
} Cs2SocietyStats;

typedef struct Cs2SocietyCitizenSnapshot {
    uint32_t id;
    uint32_t household_id;
    uint32_t home_id;
    uint32_t workplace_id;
    uint32_t age_days;
    uint16_t health;
    uint16_t happiness;
    uint16_t hunger;
    uint16_t energy;
    uint8_t state;
    uint8_t alive;
    uint8_t wellbeing;
    uint8_t health_byte;
    uint8_t leisure_counter;
    uint8_t penalty_counter;
    int32_t unemployment_counter;
    uint32_t unemployment_time_hours;
    int16_t birth_day;
    uint16_t flags;
} Cs2SocietyCitizenSnapshot;

typedef struct SocietyRuntime SocietyRuntime;

Cs2SocietyAbiVersion cs2_society_abi_version(void);
SocietyRuntime *cs2_society_create(void);
void cs2_society_destroy(SocietyRuntime *runtime);

int32_t cs2_society_add_household(SocietyRuntime *, int64_t money_cents, uint32_t *output_id);
int32_t cs2_society_add_home(SocietyRuntime *, uint32_t capacity, uint16_t comfort, uint32_t *output_id);
int32_t cs2_society_add_workplace(SocietyRuntime *, uint32_t capacity, int64_t wage_cents_per_hour, uint32_t *output_id);
int32_t cs2_society_add_citizen(SocietyRuntime *, uint32_t household_id, uint32_t age_days, uint32_t *output_id);
int32_t cs2_society_assign_home(SocietyRuntime *, uint32_t citizen_id, uint32_t home_id);
int32_t cs2_society_assign_workplace(SocietyRuntime *, uint32_t citizen_id, uint32_t workplace_id);
int32_t cs2_society_step_hour(SocietyRuntime *);

int32_t cs2_society_get_stats(const SocietyRuntime *, Cs2SocietyStats *output);
int32_t cs2_society_get_citizens(const SocietyRuntime *, Cs2SocietyCitizenSnapshot *output,
                                 uint32_t capacity, uint32_t *required_count);

#ifdef __cplusplus
}
#endif

#endif
