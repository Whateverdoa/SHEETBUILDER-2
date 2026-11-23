# Builds the native qpdf backend used by QpdfImpositionEngine (Imposition:Engine = "qpdf").
# Requires qpdf >= 12 with headers (macOS: brew install qpdf).
QPDF_PREFIX ?= $(shell brew --prefix qpdf 2>/dev/null || echo /usr/local)
CXXFLAGS ?= -std=c++17 -O2 -Wall -Wextra

sheetbuilder-qpdf: sheetbuilder-qpdf.cpp
	$(CXX) $(CXXFLAGS) -I$(QPDF_PREFIX)/include -o $@ $< -L$(QPDF_PREFIX)/lib -lqpdf

.PHONY: clean
clean:
	rm -f sheetbuilder-qpdf
