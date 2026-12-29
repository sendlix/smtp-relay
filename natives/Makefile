CXX := g++
BUILD_DIR := build
TARGET := $(BUILD_DIR)/liburing.so

SRCS := server.cpp
OBJS := $(patsubst %.cpp,$(BUILD_DIR)/%.o,$(SRCS))
DEPS := $(OBJS:.o=.d)

# Schneller Debug-Build (-O0, -g0). Falls gdb/lldb dran soll: -g0 durch -g1 ersetzen
CXXFLAGS := -fPIC -O0 -g0 -MMD -MP 

# Optional schnelleren Linker aktivieren (Kommentar entfernen, falls installiert)
# LDFLAGS_LINKER := -fuse-ld=mold
LDFLAGS := -shared -pthread -Wl,--no-undefined -Wl,-rpath,'$$ORIGIN' $(LDFLAGS_LINKER)
LDLIBS := -luring

.PHONY: all clean

all: $(TARGET)

$(TARGET): $(OBJS)
	@mkdir -p $(dir $@)
	$(CXX) $(LDFLAGS) $(OBJS) $(LDLIBS) -o $@

$(BUILD_DIR)/%.o: %.cpp
	@mkdir -p $(dir $@)
	$(CXX) $(CXXFLAGS) -c $< -o $@

-include $(DEPS)

clean:
	rm -rf $(BUILD_DIR)