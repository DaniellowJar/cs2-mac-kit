//! Small, engine-independent state core for the native UI replacement.
//!
//! The browser host is deliberately separate from this state layer. Unity can
//! call this C ABI from its main thread while the macOS WebKit adapter owns the
//! platform event loop. Keeping messages as owned UTF-8 strings also gives us a
//! stable boundary while the managed CoHTML API is migrated incrementally.

use std::collections::VecDeque;
use std::ffi::{c_char, CStr, CString};
use std::ptr;

pub mod society;

use society::{CitizenState, Society};

const VERSION: &[u8] = b"cs2-native-ui/0.1.0\0";

#[derive(Debug)]
pub struct UiRuntime {
    width: u32,
    height: u32,
    sequence: u64,
    messages: VecDeque<String>,
}

impl UiRuntime {
    fn new(width: u32, height: u32) -> Self {
        Self {
            width: width.max(1),
            height: height.max(1),
            sequence: 0,
            messages: VecDeque::new(),
        }
    }

    fn resize(&mut self, width: u32, height: u32) {
        self.width = width.max(1);
        self.height = height.max(1);
    }

    fn enqueue(&mut self, name: &str, payload: &str) {
        self.sequence = self.sequence.wrapping_add(1);
        self.messages.push_back(format!(
            "{{\"sequence\":{},\"name\":{},\"payload\":{}}}",
            self.sequence,
            json_string(name),
            if payload.is_empty() {
                "null".to_owned()
            } else {
                payload.to_owned()
            }
        ));
    }

    fn poll(&mut self) -> Option<String> {
        self.messages.pop_front()
    }
}

fn json_string(value: &str) -> String {
    let mut output = String::with_capacity(value.len() + 2);
    output.push('"');
    for character in value.chars() {
        match character {
            '"' => output.push_str("\\\""),
            '\\' => output.push_str("\\\\"),
            '\n' => output.push_str("\\n"),
            '\r' => output.push_str("\\r"),
            '\t' => output.push_str("\\t"),
            character if character < '\u{20}' => {
                output.push_str(&format!("\\u{:04x}", character as u32));
            }
            character => output.push(character),
        }
    }
    output.push('"');
    output
}

unsafe fn read_utf8(value: *const c_char) -> Option<&'static str> {
    if value.is_null() {
        return None;
    }
    CStr::from_ptr(value).to_str().ok()
}

/// Returns the ABI version of the replacement UI core.
#[no_mangle]
pub extern "C" fn cs2_ui_version() -> *const c_char {
    VERSION.as_ptr().cast()
}

/// Creates a UI runtime state object. The returned pointer is owned by the caller.
#[no_mangle]
pub extern "C" fn cs2_ui_create(width: u32, height: u32) -> *mut UiRuntime {
    Box::into_raw(Box::new(UiRuntime::new(width, height)))
}

/// Destroys a runtime created by [`cs2_ui_create`].
#[no_mangle]
pub unsafe extern "C" fn cs2_ui_destroy(runtime: *mut UiRuntime) {
    if !runtime.is_null() {
        drop(Box::from_raw(runtime));
    }
}

/// Updates the logical view size used by the WebKit adapter.
#[no_mangle]
pub unsafe extern "C" fn cs2_ui_resize(runtime: *mut UiRuntime, width: u32, height: u32) -> bool {
    let Some(runtime) = runtime.as_mut() else {
        return false;
    };
    runtime.resize(width, height);
    true
}

/// Queues a game-to-UI event. `payload` must be either empty or valid JSON.
#[no_mangle]
pub unsafe extern "C" fn cs2_ui_enqueue_event(
    runtime: *mut UiRuntime,
    name: *const c_char,
    payload: *const c_char,
) -> bool {
    let Some(runtime) = runtime.as_mut() else {
        return false;
    };
    let Some(name) = read_utf8(name) else {
        return false;
    };
    let payload = read_utf8(payload).unwrap_or_default();
    runtime.enqueue(name, payload);
    true
}

/// Returns the next queued event as an owned NUL-terminated UTF-8 string.
/// Release it with [`cs2_ui_free_string`].
#[no_mangle]
pub unsafe extern "C" fn cs2_ui_poll_event(runtime: *mut UiRuntime) -> *mut c_char {
    let Some(runtime) = runtime.as_mut() else {
        return ptr::null_mut();
    };
    let Some(message) = runtime.poll() else {
        return ptr::null_mut();
    };
    CString::new(message)
        .map(CString::into_raw)
        .unwrap_or(ptr::null_mut())
}

/// Frees a string returned by [`cs2_ui_poll_event`].
#[no_mangle]
pub unsafe extern "C" fn cs2_ui_free_string(value: *mut c_char) {
    if !value.is_null() {
        drop(CString::from_raw(value));
    }
}

/// ABI version for the Rust-owned society boundary.
#[repr(C)]
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct Cs2SocietyAbiVersion {
    pub major: u16,
    pub minor: u16,
}

/// Aggregate state exchanged with C# once per simulation snapshot.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub struct Cs2SocietyStats {
    pub tick: u64,
    pub day: u64,
    pub citizen_count: u32,
    pub living_citizen_count: u32,
    pub homeless_citizen_count: u32,
    pub working_citizen_count: u32,
    pub household_count: u32,
    pub total_money_cents: i64,
}

/// Fixed-layout per-citizen snapshot. It is intentionally a value projection;
/// C# never receives ownership of Rust containers or pointers into Rust state.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub struct Cs2SocietyCitizenSnapshot {
    pub id: u32,
    pub household_id: u32,
    pub home_id: u32,
    pub workplace_id: u32,
    pub age_days: u32,
    pub health: u16,
    pub happiness: u16,
    pub hunger: u16,
    pub energy: u16,
    pub state: u8,
    pub alive: u8,
    pub wellbeing: u8,
    pub health_byte: u8,
    pub leisure_counter: u8,
    pub penalty_counter: u8,
    pub unemployment_counter: i32,
    pub unemployment_time_hours: u32,
    pub birth_day: i16,
    pub flags: u16,
}

pub struct SocietyRuntime {
    society: Society,
}

const SOCIETY_ABI_MAJOR: u16 = 1;
const SOCIETY_ABI_MINOR: u16 = 1;
const INVALID_ID: u32 = u32::MAX;

fn to_u32(value: usize) -> Option<u32> {
    u32::try_from(value).ok()
}

fn from_u32(value: u32) -> Option<usize> {
    usize::try_from(value).ok()
}

fn state_code(state: CitizenState) -> u8 {
    match state {
        CitizenState::AtHome => 0,
        CitizenState::Working => 1,
        CitizenState::Homeless => 2,
        CitizenState::Dead => 3,
    }
}

fn citizen_snapshot(citizen: &society::Citizen) -> Cs2SocietyCitizenSnapshot {
    Cs2SocietyCitizenSnapshot {
        id: to_u32(citizen.id).unwrap_or(INVALID_ID),
        household_id: to_u32(citizen.household).unwrap_or(INVALID_ID),
        home_id: citizen.home.and_then(to_u32).unwrap_or(INVALID_ID),
        workplace_id: citizen.workplace.and_then(to_u32).unwrap_or(INVALID_ID),
        age_days: citizen.age_days,
        health: citizen.health,
        happiness: citizen.happiness,
        hunger: citizen.hunger,
        energy: citizen.energy,
        state: state_code(citizen.state),
        alive: u8::from(citizen.alive),
        wellbeing: citizen.wellbeing,
        health_byte: citizen.health_byte,
        leisure_counter: citizen.leisure_counter,
        penalty_counter: citizen.penalty_counter,
        unemployment_counter: citizen.unemployment_counter,
        unemployment_time_hours: citizen.unemployment_time_hours,
        birth_day: citizen.birth_day,
        flags: citizen.flags,
    }
}

/// Returns the current society ABI version. C# must check this before use.
#[no_mangle]
pub extern "C" fn cs2_society_abi_version() -> Cs2SocietyAbiVersion {
    Cs2SocietyAbiVersion {
        major: SOCIETY_ABI_MAJOR,
        minor: SOCIETY_ABI_MINOR,
    }
}

/// Creates an empty Rust-owned society runtime.
#[no_mangle]
pub extern "C" fn cs2_society_create() -> *mut SocietyRuntime {
    Box::into_raw(Box::new(SocietyRuntime {
        society: Society::new(),
    }))
}

/// Destroys a runtime created by [`cs2_society_create`].
#[no_mangle]
pub unsafe extern "C" fn cs2_society_destroy(runtime: *mut SocietyRuntime) {
    if !runtime.is_null() {
        drop(Box::from_raw(runtime));
    }
}

#[no_mangle]
pub unsafe extern "C" fn cs2_society_add_household(
    runtime: *mut SocietyRuntime,
    money_cents: i64,
    output_id: *mut u32,
) -> i32 {
    let Some(runtime) = runtime.as_mut() else {
        return 0;
    };
    let Some(output_id) = output_id.as_mut() else {
        return 0;
    };
    let Some(id) = to_u32(runtime.society.add_household(money_cents)) else {
        return 0;
    };
    *output_id = id;
    1
}

#[no_mangle]
pub unsafe extern "C" fn cs2_society_add_home(
    runtime: *mut SocietyRuntime,
    capacity: u32,
    comfort: u16,
    output_id: *mut u32,
) -> i32 {
    let Some(runtime) = runtime.as_mut() else {
        return 0;
    };
    let Some(output_id) = output_id.as_mut() else {
        return 0;
    };
    let Some(capacity) = from_u32(capacity) else {
        return 0;
    };
    let Some(id) = to_u32(runtime.society.add_home(capacity, comfort)) else {
        return 0;
    };
    *output_id = id;
    1
}

#[no_mangle]
pub unsafe extern "C" fn cs2_society_add_workplace(
    runtime: *mut SocietyRuntime,
    capacity: u32,
    wage_cents_per_hour: i64,
    output_id: *mut u32,
) -> i32 {
    let Some(runtime) = runtime.as_mut() else {
        return 0;
    };
    let Some(output_id) = output_id.as_mut() else {
        return 0;
    };
    let Some(capacity) = from_u32(capacity) else {
        return 0;
    };
    let Some(id) = to_u32(runtime.society.add_workplace(capacity, wage_cents_per_hour)) else {
        return 0;
    };
    *output_id = id;
    1
}

#[no_mangle]
pub unsafe extern "C" fn cs2_society_add_citizen(
    runtime: *mut SocietyRuntime,
    household_id: u32,
    age_days: u32,
    output_id: *mut u32,
) -> i32 {
    let Some(runtime) = runtime.as_mut() else {
        return 0;
    };
    let Some(output_id) = output_id.as_mut() else {
        return 0;
    };
    let Some(household_id) = from_u32(household_id) else {
        return 0;
    };
    let Ok(id) = runtime.society.add_citizen(household_id, age_days) else {
        return 0;
    };
    let Some(id) = to_u32(id) else {
        return 0;
    };
    *output_id = id;
    1
}

#[no_mangle]
pub unsafe extern "C" fn cs2_society_assign_home(
    runtime: *mut SocietyRuntime,
    citizen_id: u32,
    home_id: u32,
) -> i32 {
    let Some(runtime) = runtime.as_mut() else {
        return 0;
    };
    let (Some(citizen_id), Some(home_id)) = (from_u32(citizen_id), from_u32(home_id)) else {
        return 0;
    };
    i32::from(runtime.society.assign_home(citizen_id, home_id).is_ok())
}

#[no_mangle]
pub unsafe extern "C" fn cs2_society_assign_workplace(
    runtime: *mut SocietyRuntime,
    citizen_id: u32,
    workplace_id: u32,
) -> i32 {
    let Some(runtime) = runtime.as_mut() else {
        return 0;
    };
    let (Some(citizen_id), Some(workplace_id)) = (from_u32(citizen_id), from_u32(workplace_id))
    else {
        return 0;
    };
    i32::from(
        runtime
            .society
            .assign_workplace(citizen_id, workplace_id)
            .is_ok(),
    )
}

#[no_mangle]
pub unsafe extern "C" fn cs2_society_step_hour(runtime: *mut SocietyRuntime) -> i32 {
    let Some(runtime) = runtime.as_mut() else {
        return 0;
    };
    i32::from(runtime.society.step_hour().is_ok())
}

#[no_mangle]
pub unsafe extern "C" fn cs2_society_get_stats(
    runtime: *const SocietyRuntime,
    output: *mut Cs2SocietyStats,
) -> i32 {
    let Some(runtime) = runtime.as_ref() else {
        return 0;
    };
    let Some(output) = output.as_mut() else {
        return 0;
    };
    let living = runtime
        .society
        .citizens
        .iter()
        .filter(|citizen| citizen.alive)
        .count();
    let homeless = runtime
        .society
        .citizens
        .iter()
        .filter(|citizen| citizen.alive && citizen.home.is_none())
        .count();
    let working = runtime
        .society
        .citizens
        .iter()
        .filter(|citizen| citizen.alive && citizen.state == CitizenState::Working)
        .count();
    let Some(citizen_count) = to_u32(runtime.society.citizens.len()) else {
        return 0;
    };
    let Some(living_citizen_count) = to_u32(living) else {
        return 0;
    };
    let Some(homeless_citizen_count) = to_u32(homeless) else {
        return 0;
    };
    let Some(working_citizen_count) = to_u32(working) else {
        return 0;
    };
    let Some(household_count) = to_u32(runtime.society.households.len()) else {
        return 0;
    };
    *output = Cs2SocietyStats {
        tick: runtime.society.tick,
        day: runtime.society.day(),
        citizen_count,
        living_citizen_count,
        homeless_citizen_count,
        working_citizen_count,
        household_count,
        total_money_cents: runtime
            .society
            .households
            .iter()
            .map(|household| household.money_cents)
            .fold(0_i64, i64::saturating_add),
    };
    1
}

#[no_mangle]
pub unsafe extern "C" fn cs2_society_get_citizens(
    runtime: *const SocietyRuntime,
    output: *mut Cs2SocietyCitizenSnapshot,
    capacity: u32,
    required_count: *mut u32,
) -> i32 {
    let Some(runtime) = runtime.as_ref() else {
        return 0;
    };
    let Some(required_count) = required_count.as_mut() else {
        return 0;
    };
    let Some(count) = to_u32(runtime.society.citizens.len()) else {
        return 0;
    };
    *required_count = count;
    let Some(capacity) = from_u32(capacity) else {
        return 0;
    };
    if capacity == 0 && output.is_null() {
        return 1;
    }
    if capacity < runtime.society.citizens.len() {
        return 0;
    }
    if runtime.society.citizens.is_empty() {
        return 1;
    }
    let Some(output) = output.as_mut() else {
        return 0;
    };
    let snapshots = std::slice::from_raw_parts_mut(output, capacity);
    for (destination, citizen) in snapshots.iter_mut().zip(runtime.society.citizens.iter()) {
        *destination = citizen_snapshot(citizen);
    }
    1
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::CString;

    #[test]
    fn event_round_trip_preserves_json_payload() {
        let mut runtime = UiRuntime::new(0, 0);
        runtime.enqueue("city.info", r#"{"population":12}"#);
        assert_eq!(runtime.width, 1);
        assert_eq!(runtime.height, 1);
        assert_eq!(
            runtime.poll().as_deref(),
            Some(r#"{"sequence":1,"name":"city.info","payload":{"population":12}}"#)
        );
        assert!(runtime.poll().is_none());
    }

    #[test]
    fn c_abi_rejects_null_handles() {
        let name = CString::new("test").unwrap();
        let payload = CString::new("{}").unwrap();
        assert!(!unsafe { cs2_ui_resize(ptr::null_mut(), 10, 10) });
        assert!(!unsafe { cs2_ui_enqueue_event(ptr::null_mut(), name.as_ptr(), payload.as_ptr()) });
        assert!(unsafe { cs2_ui_poll_event(ptr::null_mut()) }.is_null());
    }

    #[test]
    fn society_abi_builds_and_projects_a_citizen_snapshot() {
        let runtime = cs2_society_create();
        assert!(!runtime.is_null());

        let mut household = u32::MAX;
        let mut home = u32::MAX;
        let mut workplace = u32::MAX;
        let mut citizen = u32::MAX;
        assert_eq!(
            unsafe { cs2_society_add_household(runtime, 0, &mut household) },
            1
        );
        assert_eq!(
            unsafe { cs2_society_add_home(runtime, 1, 800, &mut home) },
            1
        );
        assert_eq!(
            unsafe { cs2_society_add_workplace(runtime, 1, 100, &mut workplace) },
            1
        );
        assert_eq!(
            unsafe { cs2_society_add_citizen(runtime, household, 100, &mut citizen) },
            1
        );
        assert_eq!(
            unsafe { cs2_society_assign_home(runtime, citizen, home) },
            1
        );
        assert_eq!(
            unsafe { cs2_society_assign_workplace(runtime, citizen, workplace) },
            1
        );

        let mut stats = Cs2SocietyStats::default();
        assert_eq!(unsafe { cs2_society_get_stats(runtime, &mut stats) }, 1);
        assert_eq!(stats.citizen_count, 1);
        assert_eq!(stats.homeless_citizen_count, 0);

        let mut required = 0;
        assert_eq!(
            unsafe { cs2_society_get_citizens(runtime, ptr::null_mut(), 0, &mut required) },
            1
        );
        assert_eq!(required, 1);

        let mut snapshot = [Cs2SocietyCitizenSnapshot::default(); 1];
        assert_eq!(
            unsafe { cs2_society_get_citizens(runtime, snapshot.as_mut_ptr(), 1, &mut required) },
            1
        );
        assert_eq!(snapshot[0].id, citizen);
        assert_eq!(snapshot[0].home_id, home);
        assert_eq!(snapshot[0].workplace_id, workplace);
        assert_eq!(snapshot[0].wellbeing, 70);
        assert_eq!(snapshot[0].health_byte, 100);
        assert_ne!(snapshot[0].flags & society::CITIZEN_FLAG_VALID, 0);

        unsafe { cs2_society_destroy(runtime) };
    }

    #[test]
    fn society_abi_rejects_insufficient_snapshot_capacity() {
        let runtime = cs2_society_create();
        let mut household = 0;
        let mut citizen = 0;
        assert_eq!(
            unsafe { cs2_society_add_household(runtime, 0, &mut household) },
            1
        );
        assert_eq!(
            unsafe { cs2_society_add_citizen(runtime, household, 0, &mut citizen) },
            1
        );
        let mut required = 0;
        let mut snapshot = [Cs2SocietyCitizenSnapshot::default(); 1];
        assert_eq!(
            unsafe { cs2_society_get_citizens(runtime, snapshot.as_mut_ptr(), 0, &mut required) },
            0
        );
        assert_eq!(required, 1);
        unsafe { cs2_society_destroy(runtime) };
    }
}
