window.camusStorage = {
  getJson: function (key) {
    try {
      const raw = localStorage.getItem(key);
      if (raw == null || raw === "")
        return null;
      return JSON.parse(raw);
    } catch {
      return null;
    }
  },

  setJson: function (key, value) {
    try {
      localStorage.setItem(key, JSON.stringify(value));
      return true;
    } catch {
      return false;
    }
  },

  // sessionStorage: one browser tab, and it survives a reload.
  getTabValue: function (key) {
    try {
      return sessionStorage.getItem(key);
    } catch {
      return null;
    }
  },

  setTabValue: function (key, value) {
    try {
      if (value == null)
        sessionStorage.removeItem(key);
      else
        sessionStorage.setItem(key, value);
    } catch {
      // Storage is turned off; a reload then starts without the value.
    }
  }
};
