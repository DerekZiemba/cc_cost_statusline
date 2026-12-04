use super::*;

fn scratch(name: &str) -> PathBuf {
  let dir = std::env::temp_dir().join(format!("ccs-setup-{name}-{}", std::process::id()));
  let _ = std::fs::remove_dir_all(&dir);
  std::fs::create_dir_all(&dir).unwrap();
  dir
}

#[test]
fn backup_never_overwrites() {
  let dir = scratch("backup");
  let settings = dir.join("settings.json");
  let names: Vec<_> = ["a", "b", "c"]
    .iter()
    .map(|text| write_backup(&settings, text).unwrap())
    .collect();
  let file_names: Vec<_> = names.iter().map(|p| p.file_name().unwrap().to_string_lossy()).collect();
  assert_eq!(
    file_names,
    ["settings.json.bkp", "settings.json.bkp.1", "settings.json.bkp.2"]
  );
  assert_eq!(std::fs::read_to_string(&names[0]).unwrap(), "a");
  assert_eq!(std::fs::read_to_string(&names[2]).unwrap(), "c");
  let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn atomic_write_replaces_and_leaves_no_temp() {
  let dir = scratch("atomic");
  let settings = dir.join("settings.json");
  std::fs::write(&settings, "old").unwrap();
  write_atomic(&settings, b"new").unwrap();
  assert_eq!(std::fs::read_to_string(&settings).unwrap(), "new");
  assert_eq!(std::fs::read_dir(&dir).unwrap().count(), 1);
  let _ = std::fs::remove_dir_all(&dir);
}

#[cfg(unix)]
#[test]
fn atomic_write_keeps_symlink() {
  let dir = scratch("symlink");
  let (real, link) = (dir.join("real.json"), dir.join("settings.json"));
  std::fs::write(&real, "old").unwrap();
  std::os::unix::fs::symlink("real.json", &link).unwrap();
  write_atomic(&link, b"new").unwrap();
  assert!(std::fs::symlink_metadata(&link).unwrap().file_type().is_symlink());
  assert_eq!(std::fs::read_to_string(&real).unwrap(), "new");
  let _ = std::fs::remove_dir_all(&dir);
}
