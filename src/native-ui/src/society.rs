//! Deterministic, engine-independent society simulation.
//!
//! This is the first Rust-owned simulation slice. It deliberately has no
//! Unity, ECS, JSON, or FFI dependencies. The state is integer-based so a
//! replay with the same commands produces the same result on macOS and other
//! platforms. A later adapter can project this state into Unity entities.

pub type CitizenId = usize;
pub type HouseholdId = usize;
pub type HomeId = usize;
pub type WorkplaceId = usize;

pub const CITIZEN_FLAG_MALE: u16 = 1 << 3;
pub const CITIZEN_FLAG_VALID: u16 = 1 << 12;
pub const CITIZEN_FLAG_HOMELESS: u16 = 1 << 14;

const MAX_NEED: u16 = 1_000;
const STARTING_HEALTH: u16 = 1_000;
const STARTING_HAPPINESS: u16 = 700;
const HOURS_PER_DAY: u64 = 24;
const WORK_START_HOUR: u64 = 8;
const WORK_END_HOUR: u64 = 17;
const RESOURCE_PRICE_CENTS: i64 = 100;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum CitizenState {
    AtHome,
    Working,
    Homeless,
    Dead,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct Citizen {
    pub id: CitizenId,
    pub household: HouseholdId,
    pub home: Option<HomeId>,
    pub workplace: Option<WorkplaceId>,
    pub age_days: u32,
    pub health: u16,
    pub happiness: u16,
    pub hunger: u16,
    pub energy: u16,
    /// Mirrors the shipped component's byte-scale wellbeing field.
    pub wellbeing: u8,
    /// Mirrors the shipped component's byte-scale health field.
    pub health_byte: u8,
    pub leisure_counter: u8,
    pub penalty_counter: u8,
    pub unemployment_counter: i32,
    pub unemployment_time_hours: u32,
    pub birth_day: i16,
    pub flags: u16,
    pub state: CitizenState,
    pub alive: bool,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct Household {
    pub id: HouseholdId,
    pub members: Vec<CitizenId>,
    pub money_cents: i64,
    pub home: Option<HomeId>,
    pub resources: i32,
    pub consumption_per_day: i16,
    pub shopped_value_per_day: u32,
    pub shopped_value_last_day: u32,
    pub income: i32,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct Home {
    pub id: HomeId,
    pub capacity: usize,
    pub comfort: u16,
    pub occupants: Vec<CitizenId>,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct Workplace {
    pub id: WorkplaceId,
    pub capacity: usize,
    pub wage_cents_per_hour: i64,
    pub employees: Vec<CitizenId>,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum SocietyEvent {
    WagePaid {
        citizen: CitizenId,
        household: HouseholdId,
        cents: i64,
    },
    CitizenBecameHomeless {
        citizen: CitizenId,
    },
    CitizenDied {
        citizen: CitizenId,
    },
    HouseholdConsumedResources {
        household: HouseholdId,
        units: i32,
    },
    NewDay {
        day: u64,
    },
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum SocietyError {
    MissingHousehold(HouseholdId),
    MissingCitizen(CitizenId),
    MissingHome(HomeId),
    MissingWorkplace(WorkplaceId),
    HomeFull(HomeId),
    WorkplaceFull(WorkplaceId),
    CitizenAlreadyAssignedHome(CitizenId),
    CitizenAlreadyAssignedWorkplace(CitizenId),
    InvariantViolation(String),
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct Society {
    pub tick: u64,
    pub citizens: Vec<Citizen>,
    pub households: Vec<Household>,
    pub homes: Vec<Home>,
    pub workplaces: Vec<Workplace>,
    events: Vec<SocietyEvent>,
}

impl Society {
    pub fn new() -> Self {
        Self {
            tick: 0,
            citizens: Vec::new(),
            households: Vec::new(),
            homes: Vec::new(),
            workplaces: Vec::new(),
            events: Vec::new(),
        }
    }

    pub fn hour(&self) -> u64 {
        self.tick % HOURS_PER_DAY
    }

    pub fn day(&self) -> u64 {
        self.tick / HOURS_PER_DAY
    }

    pub fn take_events(&mut self) -> Vec<SocietyEvent> {
        std::mem::take(&mut self.events)
    }

    pub fn add_household(&mut self, money_cents: i64) -> HouseholdId {
        let id = self.households.len();
        self.households.push(Household {
            id,
            members: Vec::new(),
            money_cents,
            home: None,
            resources: 0,
            consumption_per_day: 0,
            shopped_value_per_day: 0,
            shopped_value_last_day: 0,
            income: 0,
        });
        id
    }

    pub fn add_home(&mut self, capacity: usize, comfort: u16) -> HomeId {
        let id = self.homes.len();
        self.homes.push(Home {
            id,
            capacity,
            comfort: comfort.min(MAX_NEED),
            occupants: Vec::new(),
        });
        id
    }

    pub fn add_workplace(&mut self, capacity: usize, wage_cents_per_hour: i64) -> WorkplaceId {
        let id = self.workplaces.len();
        self.workplaces.push(Workplace {
            id,
            capacity,
            wage_cents_per_hour: wage_cents_per_hour.max(0),
            employees: Vec::new(),
        });
        id
    }

    pub fn add_citizen(
        &mut self,
        household: HouseholdId,
        age_days: u32,
    ) -> Result<CitizenId, SocietyError> {
        self.require_household(household)?;
        let id = self.citizens.len();
        self.citizens.push(Citizen {
            id,
            household,
            home: None,
            workplace: None,
            age_days,
            health: STARTING_HEALTH,
            happiness: STARTING_HAPPINESS,
            hunger: MAX_NEED,
            energy: MAX_NEED,
            wellbeing: 70,
            health_byte: 100,
            leisure_counter: 0,
            penalty_counter: 0,
            unemployment_counter: 0,
            unemployment_time_hours: 0,
            birth_day: (age_days % 365) as i16,
            flags: CITIZEN_FLAG_VALID | CITIZEN_FLAG_HOMELESS,
            state: CitizenState::Homeless,
            alive: true,
        });
        self.households[household].members.push(id);
        Ok(id)
    }

    pub fn set_household_daily_consumption(
        &mut self,
        household: HouseholdId,
        units: i16,
    ) -> Result<(), SocietyError> {
        self.require_household(household)?;
        self.households[household].consumption_per_day = units.max(0);
        Ok(())
    }

    pub fn assign_home(&mut self, citizen: CitizenId, home: HomeId) -> Result<(), SocietyError> {
        let citizen_ref = self.citizen(citizen)?;
        if citizen_ref.home.is_some() {
            return Err(SocietyError::CitizenAlreadyAssignedHome(citizen));
        }
        let household_id = citizen_ref.household;
        let home_ref = self.home(home)?;
        if home_ref.occupants.len() >= home_ref.capacity {
            return Err(SocietyError::HomeFull(home));
        }

        let household_home = self.households[household_id].home;
        if let Some(existing) = household_home {
            if existing != home {
                return Err(SocietyError::InvariantViolation(format!(
                    "household {household_id} already has home {existing}"
                )));
            }
        } else {
            self.households[household_id].home = Some(home);
        }
        self.homes[home].occupants.push(citizen);
        self.citizens[citizen].home = Some(home);
        self.citizens[citizen].flags &= !CITIZEN_FLAG_HOMELESS;
        self.citizens[citizen].state = CitizenState::AtHome;
        Ok(())
    }

    pub fn assign_workplace(
        &mut self,
        citizen: CitizenId,
        workplace: WorkplaceId,
    ) -> Result<(), SocietyError> {
        let citizen_ref = self.citizen(citizen)?;
        if citizen_ref.workplace.is_some() {
            return Err(SocietyError::CitizenAlreadyAssignedWorkplace(citizen));
        }
        let workplace_ref = self.workplace(workplace)?;
        if workplace_ref.employees.len() >= workplace_ref.capacity {
            return Err(SocietyError::WorkplaceFull(workplace));
        }
        self.workplaces[workplace].employees.push(citizen);
        self.citizens[citizen].workplace = Some(workplace);
        Ok(())
    }

    pub fn step_hour(&mut self) -> Result<(), SocietyError> {
        let current_hour = self.hour();
        let starts_new_day = current_hour == HOURS_PER_DAY - 1;
        let citizen_count = self.citizens.len();

        for citizen_id in 0..citizen_count {
            if !self.citizens[citizen_id].alive {
                continue;
            }
            self.update_citizen(citizen_id, current_hour)?;
        }

        self.tick = self.tick.saturating_add(1);
        if starts_new_day {
            self.process_household_consumption();
            self.events.push(SocietyEvent::NewDay { day: self.day() });
            for citizen in &mut self.citizens {
                if citizen.alive {
                    citizen.age_days = citizen.age_days.saturating_add(1);
                }
            }
        }
        self.validate()
    }

    pub fn validate(&self) -> Result<(), SocietyError> {
        for (index, household) in self.households.iter().enumerate() {
            if household.id != index {
                return Err(SocietyError::InvariantViolation(format!(
                    "household id {} at index {index}",
                    household.id
                )));
            }
            if let Some(home_id) = household.home {
                let home = self.home(home_id)?;
                if home.occupants.iter().any(|&citizen_id| {
                    self.citizens
                        .get(citizen_id)
                        .map(|citizen| citizen.household != household.id)
                        .unwrap_or(true)
                }) {
                    return Err(SocietyError::InvariantViolation(format!(
                        "home {home_id} has an occupant from another household"
                    )));
                }
            }
        }

        for citizen in &self.citizens {
            if citizen.id >= self.citizens.len() {
                return Err(SocietyError::InvariantViolation(format!(
                    "citizen id {} is out of range",
                    citizen.id
                )));
            }
            self.require_household(citizen.household)?;
            if let Some(home_id) = citizen.home {
                let home = self.home(home_id)?;
                if !home.occupants.contains(&citizen.id) {
                    return Err(SocietyError::InvariantViolation(format!(
                        "citizen {} missing from home {} occupants",
                        citizen.id, home_id
                    )));
                }
            }
            if citizen.health > MAX_NEED
                || citizen.happiness > MAX_NEED
                || citizen.hunger > MAX_NEED
                || citizen.energy > MAX_NEED
            {
                return Err(SocietyError::InvariantViolation(format!(
                    "citizen {} has a value above the maximum",
                    citizen.id
                )));
            }
            if citizen.health_byte > 100 || citizen.wellbeing > 100 {
                return Err(SocietyError::InvariantViolation(format!(
                    "citizen {} has invalid byte health/wellbeing",
                    citizen.id
                )));
            }
            if citizen.home.is_some() && (citizen.flags & CITIZEN_FLAG_HOMELESS) != 0 {
                return Err(SocietyError::InvariantViolation(format!(
                    "citizen {} has a home and homeless flag",
                    citizen.id
                )));
            }
            if citizen.home.is_none()
                && citizen.alive
                && (citizen.flags & CITIZEN_FLAG_HOMELESS) == 0
            {
                return Err(SocietyError::InvariantViolation(format!(
                    "citizen {} lacks home and homeless flag",
                    citizen.id
                )));
            }
            if citizen.alive != (citizen.state != CitizenState::Dead) {
                return Err(SocietyError::InvariantViolation(format!(
                    "citizen {} alive/state mismatch",
                    citizen.id
                )));
            }
        }
        Ok(())
    }

    fn update_citizen(&mut self, citizen_id: CitizenId, hour: u64) -> Result<(), SocietyError> {
        let has_home = self.citizens[citizen_id].home.is_some();
        let workplace_id = self.citizens[citizen_id].workplace;
        let is_working = workplace_id.is_some() && (WORK_START_HOUR..WORK_END_HOUR).contains(&hour);
        let household_id = self.citizens[citizen_id].household;

        let citizen = &mut self.citizens[citizen_id];
        if is_working {
            citizen.state = CitizenState::Working;
            citizen.unemployment_counter = 0;
            citizen.unemployment_time_hours = 0;
            citizen.energy = citizen.energy.saturating_sub(35);
            citizen.hunger = citizen.hunger.saturating_sub(25);
        } else if has_home {
            citizen.state = CitizenState::AtHome;
            if workplace_id.is_none() {
                citizen.unemployment_counter = citizen.unemployment_counter.saturating_add(1);
                citizen.unemployment_time_hours = citizen.unemployment_time_hours.saturating_add(1);
            }
            if !(WORK_START_HOUR..WORK_END_HOUR).contains(&hour) {
                citizen.energy = citizen.energy.saturating_add(55).min(MAX_NEED);
            } else {
                citizen.energy = citizen.energy.saturating_sub(10);
            }
            citizen.hunger = citizen.hunger.saturating_sub(15);
        } else {
            citizen.state = CitizenState::Homeless;
            citizen.flags |= CITIZEN_FLAG_HOMELESS;
            citizen.energy = citizen.energy.saturating_sub(50);
            citizen.hunger = citizen.hunger.saturating_sub(35);
            citizen.happiness = citizen.happiness.saturating_sub(12);
            if !self
                .events
                .iter()
                .any(|event| matches!(event, SocietyEvent::CitizenBecameHomeless { citizen: id } if *id == citizen_id))
            {
                self.events
                    .push(SocietyEvent::CitizenBecameHomeless { citizen: citizen_id });
            }
        }

        let citizen = &mut self.citizens[citizen_id];
        if citizen.hunger == 0 {
            citizen.health = citizen.health.saturating_sub(20);
            citizen.health_byte = citizen.health_byte.saturating_sub(2);
            citizen.wellbeing = citizen.wellbeing.saturating_sub(4);
            citizen.happiness = citizen.happiness.saturating_sub(20);
        } else if citizen.hunger < 250 {
            citizen.health = citizen.health.saturating_sub(5);
            citizen.health_byte = citizen.health_byte.saturating_sub(1);
            citizen.wellbeing = citizen.wellbeing.saturating_sub(1);
            citizen.happiness = citizen.happiness.saturating_sub(5);
        }
        if citizen.energy == 0 {
            citizen.health = citizen.health.saturating_sub(10);
            citizen.health_byte = citizen.health_byte.saturating_sub(1);
            citizen.wellbeing = citizen.wellbeing.saturating_sub(2);
            citizen.happiness = citizen.happiness.saturating_sub(10);
        }

        citizen.wellbeing = if citizen.home.is_some() {
            citizen.wellbeing.saturating_add(1).min(100)
        } else {
            citizen.wellbeing.saturating_sub(1)
        };

        if let Some(workplace_id) = workplace_id.filter(|_| is_working) {
            let wage = self.workplaces[workplace_id].wage_cents_per_hour;
            self.households[household_id].money_cents = self.households[household_id]
                .money_cents
                .saturating_add(wage);
            self.households[household_id].income = self.households[household_id]
                .income
                .saturating_add(i32::try_from(wage).unwrap_or(i32::MAX));
            self.events.push(SocietyEvent::WagePaid {
                citizen: citizen_id,
                household: household_id,
                cents: wage,
            });
        }

        if self.citizens[citizen_id].health == 0 {
            self.citizens[citizen_id].alive = false;
            self.citizens[citizen_id].state = CitizenState::Dead;
            self.events.push(SocietyEvent::CitizenDied {
                citizen: citizen_id,
            });
        }
        Ok(())
    }

    fn process_household_consumption(&mut self) {
        for household in &mut self.households {
            household.shopped_value_last_day = household.shopped_value_per_day;
            household.shopped_value_per_day = 0;

            let required = i32::from(household.consumption_per_day).max(0);
            let deficit = required.saturating_sub(household.resources);
            let affordable = household
                .money_cents
                .div_euclid(RESOURCE_PRICE_CENTS)
                .clamp(0, i64::from(i32::MAX)) as i32;
            let purchased = deficit.min(affordable);
            household.money_cents = household
                .money_cents
                .saturating_sub(i64::from(purchased) * RESOURCE_PRICE_CENTS);
            household.resources = household.resources.saturating_add(purchased);
            household.shopped_value_per_day =
                u32::try_from(i64::from(purchased) * RESOURCE_PRICE_CENTS).unwrap_or(u32::MAX);

            let consumed = required.min(household.resources);
            household.resources = household.resources.saturating_sub(consumed);
            if consumed > 0 {
                self.events.push(SocietyEvent::HouseholdConsumedResources {
                    household: household.id,
                    units: consumed,
                });
            }
            let members = household.members.clone();
            for citizen_id in members {
                if let Some(citizen) = self.citizens.get_mut(citizen_id) {
                    citizen.hunger = if consumed > 0 {
                        (citizen.hunger + MAX_NEED / 2).min(MAX_NEED)
                    } else {
                        citizen.hunger
                    };
                }
            }
        }
    }

    fn require_household(&self, id: HouseholdId) -> Result<(), SocietyError> {
        self.households
            .get(id)
            .map(|_| ())
            .ok_or(SocietyError::MissingHousehold(id))
    }

    fn citizen(&self, id: CitizenId) -> Result<&Citizen, SocietyError> {
        self.citizens
            .get(id)
            .ok_or(SocietyError::MissingCitizen(id))
    }

    fn home(&self, id: HomeId) -> Result<&Home, SocietyError> {
        self.homes.get(id).ok_or(SocietyError::MissingHome(id))
    }

    fn workplace(&self, id: WorkplaceId) -> Result<&Workplace, SocietyError> {
        self.workplaces
            .get(id)
            .ok_or(SocietyError::MissingWorkplace(id))
    }
}

impl Default for Society {
    fn default() -> Self {
        Self::new()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn working_society() -> (Society, CitizenId, HouseholdId) {
        let mut society = Society::new();
        let household = society.add_household(0);
        let home = society.add_home(2, 800);
        let workplace = society.add_workplace(1, 125);
        let citizen = society.add_citizen(household, 25 * 365).unwrap();
        society.assign_home(citizen, home).unwrap();
        society.assign_workplace(citizen, workplace).unwrap();
        society.tick = WORK_START_HOUR;
        (society, citizen, household)
    }

    #[test]
    fn citizen_is_paid_during_work_hours() {
        let (mut society, citizen, household) = working_society();
        society.step_hour().unwrap();
        assert_eq!(society.households[household].money_cents, 125);
        assert_eq!(society.citizens[citizen].state, CitizenState::Working);
        assert!(society.events.iter().any(|event| matches!(
            event,
            SocietyEvent::WagePaid { citizen: id, cents: 125, .. } if *id == citizen
        )));
    }

    #[test]
    fn homeless_citizen_loses_welfare_but_remains_valid() {
        let mut society = Society::new();
        let household = society.add_household(0);
        let citizen = society.add_citizen(household, 20 * 365).unwrap();
        let initial_happiness = society.citizens[citizen].happiness;
        society.step_hour().unwrap();
        assert_eq!(society.citizens[citizen].state, CitizenState::Homeless);
        assert!(society.citizens[citizen].happiness < initial_happiness);
        assert!(society.events.iter().any(|event| matches!(
            event,
            SocietyEvent::CitizenBecameHomeless { citizen: id } if *id == citizen
        )));
        society.validate().unwrap();
    }

    #[test]
    fn aging_happens_at_the_day_boundary() {
        let mut society = Society::new();
        let household = society.add_household(0);
        let citizen = society.add_citizen(household, 365).unwrap();
        society.tick = HOURS_PER_DAY - 1;
        society.step_hour().unwrap();
        assert_eq!(society.citizens[citizen].age_days, 366);
        assert_eq!(society.day(), 1);
        assert!(society.events.contains(&SocietyEvent::NewDay { day: 1 }));
    }

    #[test]
    fn capacity_and_duplicate_assignments_are_rejected() {
        let mut society = Society::new();
        let household = society.add_household(0);
        let home = society.add_home(1, 500);
        let first = society.add_citizen(household, 20).unwrap();
        let second = society.add_citizen(household, 20).unwrap();
        society.assign_home(first, home).unwrap();
        assert_eq!(
            society.assign_home(first, home),
            Err(SocietyError::CitizenAlreadyAssignedHome(first))
        );
        assert_eq!(
            society.assign_home(second, home),
            Err(SocietyError::HomeFull(home))
        );
    }

    #[test]
    fn identical_inputs_replay_identically() {
        let (mut left, _, _) = working_society();
        let mut right = left.clone();
        for _ in 0..72 {
            left.step_hour().unwrap();
            right.step_hour().unwrap();
        }
        assert_eq!(left, right);
    }

    #[test]
    fn households_buy_and_consume_daily_resources_from_income() {
        let (mut society, citizen, household) = working_society();
        society
            .set_household_daily_consumption(household, 2)
            .unwrap();

        for _ in 0..24 {
            society.step_hour().unwrap();
        }

        assert_eq!(society.households[household].shopped_value_per_day, 200);
        assert_eq!(society.households[household].resources, 0);
        assert_eq!(society.households[household].money_cents, 925);
        assert!(society.citizens[citizen].hunger > 0);
        assert!(society.events.iter().any(|event| matches!(
            event,
            SocietyEvent::HouseholdConsumedResources { household: id, units: 2 } if *id == household
        )));
    }

    #[test]
    fn households_cannot_buy_resources_without_money() {
        let mut society = Society::new();
        let household = society.add_household(0);
        let citizen = society.add_citizen(household, 20 * 365).unwrap();
        society
            .set_household_daily_consumption(household, 2)
            .unwrap();
        for _ in 0..24 {
            society.step_hour().unwrap();
        }
        assert_eq!(society.households[household].shopped_value_last_day, 0);
        assert_eq!(society.households[household].resources, 0);
        assert!(society.citizens[citizen].hunger < MAX_NEED);
        assert!(!society.events.iter().any(|event| matches!(
            event,
            SocietyEvent::HouseholdConsumedResources { household: id, .. } if *id == household
        )));
    }

    #[test]
    fn shipped_style_citizen_flags_follow_home_assignment() {
        let mut society = Society::new();
        let household = society.add_household(0);
        let home = society.add_home(1, 500);
        let citizen = society.add_citizen(household, 20 * 365).unwrap();
        assert_ne!(society.citizens[citizen].flags & CITIZEN_FLAG_VALID, 0);
        assert_ne!(society.citizens[citizen].flags & CITIZEN_FLAG_HOMELESS, 0);
        society.assign_home(citizen, home).unwrap();
        assert_eq!(society.citizens[citizen].flags & CITIZEN_FLAG_HOMELESS, 0);
        society.validate().unwrap();
    }

    #[test]
    fn unemployed_citizen_accumulates_unemployment_time() {
        let mut society = Society::new();
        let household = society.add_household(0);
        let home = society.add_home(1, 500);
        let citizen = society.add_citizen(household, 20 * 365).unwrap();
        society.assign_home(citizen, home).unwrap();
        society.step_hour().unwrap();
        assert_eq!(society.citizens[citizen].unemployment_counter, 1);
        assert_eq!(society.citizens[citizen].unemployment_time_hours, 1);
    }
}
