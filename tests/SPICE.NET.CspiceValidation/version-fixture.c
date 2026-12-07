/* Test-only ABI. Build once with OLD_TOOLKIT and once without.
   Both builds intentionally omit the numerical entry points. */
#ifdef _WIN32
#define EXPORT __declspec(dllexport)
#else
#define EXPORT __attribute__((visibility("default")))
#endif
EXPORT const char *tkvrsn_c(const char *item)
{
    (void)item;
#ifdef OLD_TOOLKIT
    return "CSPICE_N0066";
#else
    return "CSPICE_N0067";
#endif
}
