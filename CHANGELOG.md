# Changelog

## 1.0.0

- Initial release.
- Adds a **Colonists** row to the cyclical mission **Resource Count** end
  condition, so a mission can stop after carrying a set number of passengers.
- Counts passengers on the outbound leg and keeps crew modules in the plan.
- The Colonists row uses a human icon and has no resource dropdown.
- Logs each leg's crew load (`Cyclical leg A->B: crew=N`) for verification.
