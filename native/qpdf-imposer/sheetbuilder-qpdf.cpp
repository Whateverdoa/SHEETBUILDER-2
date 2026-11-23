// sheetbuilder-qpdf: native qpdf backend for SheetBuilder's QpdfImpositionEngine.
//
//   sheetbuilder-qpdf sizes  <source.pdf>                       -> one "width height" line per page
//   sheetbuilder-qpdf impose <source.pdf> <plan.txt> <out.pdf> [--emulate-itext-rounding]
//
// The plan comes from SheetBuilder's ImpositionPlanner (C#), so every engine places pages identically:
//   rotation <degrees>
//   sheet <width> <height>
//   p <sourcePageNumber> <x> <y> <width> <height>      (lower-left of the unrotated page box)
// While imposing, "S <sheetsDone> <pagesPlaced>" is written to stdout after every sheet.
// Errors go to stderr with exit code 2.
//
// Mirrors ITextImpositionEngine: strips /DPart (PDF/VT document parts), turns each source page into
// a Form XObject, shares one form between identical labels, rotates about the label centre, and
// writes Flate-compressed object streams. Coordinates are written exactly (iText rounds to 2
// decimals); --emulate-itext-rounding reproduces iText's rounding for pixel-equivalence tests only.

#include <qpdf/QPDF.hh>
#include <qpdf/QPDFObjectHandle.hh>
#include <qpdf/QPDFPageDocumentHelper.hh>
#include <qpdf/QPDFPageObjectHelper.hh>
#include <qpdf/QPDFWriter.hh>

#include <cmath>
#include <cstdio>
#include <fstream>
#include <iostream>
#include <map>
#include <set>
#include <sstream>
#include <string>
#include <unordered_map>
#include <vector>

namespace
{
    struct Placement
    {
        int page;
        double x, y, w, h;
    };

    struct Sheet
    {
        double w, h;
        std::vector<Placement> placements;
    };

    struct Plan
    {
        int rotation = 0;
        std::vector<Sheet> sheets;
    };

    bool emulate_itext = false;

    std::string num(double v)
    {
        if (emulate_itext) {
            v = std::round(v * 100.0) / 100.0;
        }
        if (std::fabs(v) < 5e-7) {
            return "0";
        }
        char buf[64];
        std::snprintf(buf, sizeof(buf), "%.6f", v);
        std::string s(buf);
        s.erase(s.find_last_not_of('0') + 1);
        if (s.back() == '.') {
            s.pop_back();
        }
        return s;
    }

    QPDFObjectHandle real(double v)
    {
        return QPDFObjectHandle::parse(num(v));
    }

    Plan read_plan(std::string const& path)
    {
        std::ifstream in(path);
        if (!in) {
            throw std::runtime_error("cannot open plan " + path);
        }
        Plan plan;
        std::string tag;
        while (in >> tag) {
            if (tag == "rotation") {
                in >> plan.rotation;
            } else if (tag == "sheet") {
                Sheet s{};
                in >> s.w >> s.h;
                plan.sheets.push_back(s);
            } else if (tag == "p") {
                if (plan.sheets.empty()) {
                    throw std::runtime_error("placement before first sheet in plan");
                }
                Placement p{};
                in >> p.page >> p.x >> p.y >> p.w >> p.h;
                plan.sheets.back().placements.push_back(p);
            } else {
                throw std::runtime_error("unknown plan line: " + tag);
            }
            if (in.fail()) {
                throw std::runtime_error("malformed plan line: " + tag);
            }
        }
        return plan;
    }

    // Keys CopyAsFormXObject/getFormXObjectForPage do not carry into the form, so they may differ
    // between pages that still produce identical forms.
    std::set<std::string> const not_in_form{"/Parent", "/Annots", "/StructParents", "/B", "/DPart"};

    // Everything that ends up in the form for this page (attributes were pushed to the page, so
    // inherited resources and boxes are included). Empty = never share.
    std::string form_identity(QPDFObjectHandle page, std::map<QPDFObjGen, int> const& content_use)
    {
        auto contents = page.getKey("/Contents");
        if (contents.isIndirect()) {
            auto it = content_use.find(contents.getObjGen());
            if (it == content_use.end() || it->second < 2) {
                return {}; // content used by one page only: nothing to share
            }
        } else if (!contents.isArray()) {
            return {};
        }
        std::string id;
        for (auto const& key: page.getKeys()) {
            if (!not_in_form.count(key)) {
                id += key + "=" + page.getKey(key).unparse() + "\n";
            }
        }
        return id;
    }

    int sizes(std::string const& source)
    {
        QPDF pdf;
        pdf.processFile(source.c_str());
        for (auto& page: QPDFPageDocumentHelper(pdf).getAllPages()) {
            auto box = page.getMediaBox().getArrayAsRectangle();
            std::cout << num(box.urx - box.llx) << ' ' << num(box.ury - box.lly) << '\n';
        }
        return 0;
    }

    int impose(std::string const& source, std::string const& plan_path, std::string const& output)
    {
        auto plan = read_plan(plan_path);

        QPDF src;
        src.processFile(source.c_str());
        src.pushInheritedAttributesToPage();
        auto const& pages = src.getAllPages();
        std::map<QPDFObjGen, int> content_use;
        for (auto page: pages) {
            page.removeKey("/DPart");
            auto c = page.getKey("/Contents");
            if (c.isIndirect()) {
                ++content_use[c.getObjGen()];
            }
        }

        QPDF out;
        out.emptyPDF();
        QPDFPageDocumentHelper out_pages(out);

        std::unordered_map<std::string, QPDFObjectHandle> shared; // identity -> copied form
        double rad = plan.rotation * M_PI / 180.0;
        double cs = std::cos(rad), sn = std::sin(rad);
        size_t sheets_done = 0, placed = 0;

        for (auto const& sheet: plan.sheets) {
            auto xobjects = QPDFObjectHandle::newDictionary();
            std::map<QPDFObjGen, std::string> names;
            std::ostringstream ops;

            for (auto const& p: sheet.placements) {
                if (p.page < 1 || static_cast<size_t>(p.page) > pages.size()) {
                    throw std::runtime_error("plan references page " + std::to_string(p.page) +
                                             " but source has " + std::to_string(pages.size()));
                }
                auto page = pages[static_cast<size_t>(p.page - 1)];
                auto id = form_identity(page, content_use);
                QPDFObjectHandle form;
                if (!id.empty()) {
                    auto it = shared.find(id);
                    if (it != shared.end()) {
                        form = it->second;
                    }
                }
                if (!form) {
                    // false: like iText's CopyAsFormXObject, ignore /Rotate and /UserUnit.
                    auto local = QPDFPageObjectHelper(page).getFormXObjectForPage(false);
                    form = out.copyForeignObject(local);
                    if (emulate_itext) {
                        auto b = form.getKey("/BBox").getArrayAsRectangle();
                        form.replaceKey("/BBox", QPDFObjectHandle::newArray(
                            {real(b.llx), real(b.lly), real(b.urx), real(b.ury)}));
                    }
                    if (!id.empty()) {
                        shared.emplace(id, form);
                    }
                }

                auto og = form.getObjGen();
                auto nit = names.find(og);
                if (nit == names.end()) {
                    nit = names.emplace(og, "/Fx" + std::to_string(names.size())).first;
                    xobjects.replaceKey(nit->second, form);
                }

                // Same as iText AddXObjectAt: map the form's BBox lower-left onto (x, y).
                auto b = form.getKey("/BBox").getArrayAsRectangle();
                std::string place = "1 0 0 1 " + num(p.x - b.llx) + " " + num(p.y - b.lly) + " cm " + nit->second + " Do";
                if (plan.rotation != 0) {
                    double cx = p.x + p.w / 2, cy = p.y + p.h / 2;
                    ops << "q 1 0 0 1 " << num(cx) << ' ' << num(cy) << " cm " << num(cs) << ' ' << num(sn) << ' '
                        << num(-sn) << ' ' << num(cs) << " 0 0 cm 1 0 0 1 " << num(-cx) << ' ' << num(-cy) << " cm "
                        << place << " Q\n";
                } else {
                    ops << "q " << place << " Q\n";
                }
                ++placed;
            }

            auto resources = QPDFObjectHandle::newDictionary();
            resources.replaceKey("/XObject", xobjects);
            auto dict = QPDFObjectHandle::newDictionary();
            dict.replaceKey("/Type", QPDFObjectHandle::newName("/Page"));
            dict.replaceKey("/MediaBox", QPDFObjectHandle::newArray({real(0), real(0), real(sheet.w), real(sheet.h)}));
            dict.replaceKey("/Resources", resources);
            dict.replaceKey("/Contents", QPDFObjectHandle::newStream(&out, ops.str()));
            out_pages.addPage(QPDFPageObjectHelper(out.makeIndirectObject(dict)), false);

            std::cout << "S " << ++sheets_done << ' ' << placed << '\n' << std::flush;
        }

        QPDFWriter w(out, output.c_str());
        w.setObjectStreamMode(qpdf_o_generate);
        w.setCompressStreams(true);
        w.setDecodeLevel(qpdf_dl_none); // pass existing compressed streams through untouched
        w.write();
        return 0;
    }
} // namespace

int main(int argc, char* argv[])
{
    try {
        std::vector<std::string> args(argv + 1, argv + argc);
        if (args.size() == 2 && args[0] == "sizes") {
            return sizes(args[1]);
        }
        if ((args.size() == 4 || args.size() == 5) && args[0] == "impose") {
            emulate_itext = args.size() == 5 && args[4] == "--emulate-itext-rounding";
            return impose(args[1], args[2], args[3]);
        }
        std::cerr << "usage: sheetbuilder-qpdf sizes <source.pdf>\n"
                     "       sheetbuilder-qpdf impose <source.pdf> <plan.txt> <out.pdf> [--emulate-itext-rounding]\n";
        return 2;
    } catch (std::exception const& e) {
        std::cerr << "sheetbuilder-qpdf: " << e.what() << '\n';
        return 2;
    }
}
